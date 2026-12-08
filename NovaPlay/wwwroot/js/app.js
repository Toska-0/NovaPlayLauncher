import { sound } from './audio.js';
import { InputManager } from './gamepad.js';

const CACHE_BASE = 'https://cache.novaplay/';

const state = {
  games: [],
  settings: {
    soundEnabled: true,
    soundVolume: 0.7,
    fullscreen: true,
    controllerStyle: 'auto',
    autoScanOnStartup: true,
    customScanFolders: []
  },
  tab: 'home', // home, library, favorites, settings
  homeIndex: 0,
  homeFocusRow: 'carousel', // carousel | actions
  homeActionIdx: 0, // 0=play, 1=details, 2=fav
  libFilter: 'all',
  libSearch: '',
  libSort: 'recent',
  gridIndex: 0,
  detailsGameId: null,
  activeHeroLayer: 'a',
  gpConnected: false,
  detectedPadType: 'xbox',
  isLaunching: false,
  clientSource: 'Steam',
  clientGames: [],
  clientSearch: '',
  selectedClientGame: null,
  downloads: []
};

const TABS = ['home', 'library', 'favorites', 'clients', 'downloads', 'emulators', 'settings'];

function send(action, payload = {}) {
  window.chrome?.webview?.postMessage({ action, payload });
}

function cacheUrl(file) {
  return file ? `${CACHE_BASE}${encodeURIComponent(file)}` : '';
}

function sortedHomeGames() {
  return [...state.games]
    .filter(g => !g.isHidden)
    .sort((a, b) => {
      const ta = a.lastPlayed ? new Date(a.lastPlayed).getTime() : 0;
      const tb = b.lastPlayed ? new Date(b.lastPlayed).getTime() : 0;
      if (tb !== ta) return tb - ta;
      if (b.isFavorite !== a.isFavorite) return b.isFavorite ? 1 : -1;
      return a.title.localeCompare(b.title);
    });
}

function filteredLibraryGames(onlyFavorites = false) {
  const q = state.libSearch.trim().toLowerCase();
  let list = state.games.filter(g => !g.isHidden);
  if (onlyFavorites) list = list.filter(g => g.isFavorite);
  else if (state.libFilter !== 'all') list = list.filter(g => g.source === state.libFilter);

  if (q) list = list.filter(g => g.title.toLowerCase().includes(q));

  if (state.libSort === 'alpha') {
    list.sort((a, b) => a.title.localeCompare(b.title));
  } else if (state.libSort === 'playtime') {
    list.sort((a, b) => (b.playTimeMinutes || 0) - (a.playTimeMinutes || 0));
  } else {
    list.sort((a, b) => {
      const ta = a.lastPlayed ? new Date(a.lastPlayed).getTime() : 0;
      const tb = b.lastPlayed ? new Date(b.lastPlayed).getTime() : 0;
      return tb !== ta ? tb - ta : a.title.localeCompare(b.title);
    });
  }
  return list;
}

// ─── RENDERING ────────────────────────────────────────────────────────────────
function emulatorGames() {
  const emuNames = new Set((state.settings.emulators || []).map(e => (e.name || '').toLowerCase()));
  return state.games.filter(g => emuNames.has((g.source || '').toLowerCase()) || g.source === 'Emulator');
}

function renderAll() {
  document.getElementById('lib-count').textContent = state.games.length;
  renderHome();
  renderGrid('library-grid', filteredLibraryGames(false));
  renderGrid('favorites-grid', filteredLibraryGames(true));
  renderGrid('emulators-grid', emulatorGames());
  renderSettings();
  renderHud();
}

function renderHome() {
  const list = sortedHomeGames();
  const emptyEl = document.getElementById('home-empty');
  const contentEl = document.getElementById('home-content');

  if (list.length === 0) {
    emptyEl.classList.remove('hidden');
    contentEl.classList.add('hidden');
    setHeroBackground(null, '#3b82f6');
    return;
  }

  emptyEl.classList.add('hidden');
  contentEl.classList.remove('hidden');

  if (state.homeIndex > list.length) state.homeIndex = list.length;
  if (state.homeIndex < 0) state.homeIndex = 0;

  const track = document.getElementById('carousel-track');
  track.innerHTML = '';

  list.forEach((g, idx) => {
    const card = document.createElement('div');
    card.className = 'carousel-card' + (idx === state.homeIndex ? ' active' : '');
    const imgFile = g.coverFile || g.headerFile;

    if (imgFile) {
      const img = document.createElement('img');
      img.src = cacheUrl(imgFile);
      img.alt = g.title;
      card.appendChild(img);
    } else {
      const fb = document.createElement('div');
      fb.className = 'card-fallback';
      if (g.iconFile) {
        const ic = document.createElement('img');
        ic.src = cacheUrl(g.iconFile);
        fb.appendChild(ic);
      }
      const sp = document.createElement('span');
      sp.textContent = g.title;
      fb.appendChild(sp);
      card.appendChild(fb);
    }

    const srcBadge = document.createElement('div');
    srcBadge.className = 'card-source';
    srcBadge.textContent = g.source;
    card.appendChild(srcBadge);

    const tbar = document.createElement('div');
    tbar.className = 'card-title-bar';
    tbar.textContent = g.title;
    card.appendChild(tbar);

    card.addEventListener('click', () => {
      if (state.homeIndex === idx) {
        launchGame(g.id);
      } else {
        sound.playNav();
        state.homeIndex = idx;
        renderHome();
      }
    });
    track.appendChild(card);
  });

  // Add Game card at the end of the list
  const addIdx = list.length;
  const addCard = document.createElement('div');
  addCard.className = 'carousel-card add-card' + (state.homeIndex === addIdx ? ' active' : '');
  addCard.innerHTML = '<div class="add-card-plus">+</div><div class="add-card-label">Добавить игру</div>';
  addCard.addEventListener('click', () => {
    sound.playConfirm();
    if (state.homeIndex !== addIdx) {
      state.homeIndex = addIdx;
      renderHome();
    }
    openAddGameModal();
  });
  track.appendChild(addCard);

  // Scroll carousel smoothly so active card stays visible
  const offset = Math.max(0, state.homeIndex * 194 - 180);
  track.style.transform = `translateX(-${offset}px)`;

  // Update Hero Info
  const selected = list[state.homeIndex] || null;
  updateHeroInfo(selected);
  updateHomeActionFocus();
}

function updateHeroInfo(g) {
  if (!g) {
    setHeroBackground(null, '#6366f1');
    document.getElementById('hero-logo-img').classList.add('hidden');
    const tf = document.getElementById('hero-title-fallback');
    tf.textContent = 'Добавить игру';
    tf.classList.remove('hidden');
    document.getElementById('hero-meta').innerHTML = '<span class="meta-pill">Steam</span><span class="meta-pill">Локальная (.exe)</span>';
    document.getElementById('hero-desc').textContent = 'Нажмите на карточку, чтобы добавить игру из библиотеки Steam или выбрать локальный .exe файл.';
    document.getElementById('hero-stats').innerHTML = '';
    document.getElementById('home-achievements').classList.add('hidden');
    return;
  }
  const heroFile = g.heroFile || g.headerFile || g.coverFile;
  setHeroBackground(heroFile ? cacheUrl(heroFile) : null, g.accentColor || '#3b82f6');

  const logoImg = document.getElementById('hero-logo-img');
  const titleFallback = document.getElementById('hero-title-fallback');
  if (g.logoFile) {
    logoImg.src = cacheUrl(g.logoFile);
    logoImg.classList.remove('hidden');
    titleFallback.classList.add('hidden');
  } else {
    logoImg.classList.add('hidden');
    titleFallback.textContent = g.title;
    titleFallback.classList.remove('hidden');
  }

  const metaEl = document.getElementById('hero-meta');
  metaEl.innerHTML = '';
  const addPill = (text, cls = 'meta-pill') => {
    if (!text) return;
    const s = document.createElement('span');
    s.className = cls;
    s.textContent = text;
    metaEl.appendChild(s);
  };
  addPill(g.source);
  const statusLabels = { playing: '▶ Прохожу', completed: '✔ Пройдена', backlog: '📌 В планах', dropped: '⏸ Заброшена' };
  if (g.playStatus && statusLabels[g.playStatus]) addPill(statusLabels[g.playStatus]);
  if (g.personalRating > 0) addPill(`★ ${g.personalRating}/10`);
  if (g.releaseDate) addPill(g.releaseDate);
  (g.genres || []).slice(0, 3).forEach(gen => addPill(gen));
  if (g.hltbMainHours) addPill(`⏱ ${g.hltbMainHours} ч.`);
  if (g.metacriticScore) addPill(`Metacritic ${g.metacriticScore}`, 'meta-pill score');

  document.getElementById('hero-desc').textContent =
    g.shortDescription || g.description || 'Описание не загружено. Нажмите «Подробнее», чтобы найти игру в Steam.';

  const favBtn = document.getElementById('btn-fav');
  favBtn.classList.toggle('fav-active', !!g.isFavorite);

  const playBtn = document.getElementById('btn-play');
  const playSpan = document.querySelector('#btn-play span');
  const isRunning = (state.runningGameIds || []).includes(g.id);
  if (playBtn) playBtn.classList.toggle('is-running', isRunning);
  if (playSpan) {
    playSpan.textContent = isRunning
      ? 'УЖЕ ЗАПУЩЕНО'
      : (g.isInstalled === false ? 'СКАЧАТЬ' : 'ИГРАТЬ');
  }

  const statsEl = document.getElementById('hero-stats');
  const mins = g.playTimeMinutes || 0;
  const timeStr = mins >= 60 ? `${(mins / 60).toFixed(1)} ч.` : `${mins} мин.`;
  const lastStr = g.lastPlayed ? new Date(g.lastPlayed).toLocaleDateString('ru-RU') : 'Не запускалась';
  const achStat = g.totalAchievements > 0
    ? `<div class="stat-item"><span class="stat-label">Достижения</span><span class="stat-value">${g.unlockedAchievements || 0} / ${g.totalAchievements}</span></div>`
    : '';
  statsEl.innerHTML = `
    <div class="stat-item"><span class="stat-label">В игре</span><span class="stat-value">${timeStr}</span></div>
    <div class="stat-item"><span class="stat-label">Последний запуск</span><span class="stat-value">${lastStr}</span></div>
    ${achStat}
  `;

  renderHomeAchievements(g);

  if (state.tab === 'home' && !state.isLaunching) {
    sound.scheduleGameMusic(g.themeFile ? cacheUrl(g.themeFile) : null);
    if (!g.themeFetched && themeLoadingGameId !== g.id) {
      themeLoadingGameId = g.id;
      send('loadThemeMusic', { id: g.id });
    }
    if (!g.trailerFetched && state.settings.videoBackgrounds && trailerLoadingGameId !== g.id) {
      trailerLoadingGameId = g.id;
      send('loadTrailer', { id: g.id });
    }
    scheduleTrailer(g);
  }
}

let trailerTimer = null;
let hlsInstance = null;
let trailerLoadingGameId = null;
let currentTrailerUrl = null;

function stopTrailer() {
  if (trailerTimer) { clearTimeout(trailerTimer); trailerTimer = null; }
  currentTrailerUrl = null;
  const vid = document.getElementById('hero-video');
  if (!vid) return;
  vid.classList.remove('active');
  vid.pause();
  if (hlsInstance) { hlsInstance.destroy(); hlsInstance = null; }
  vid.removeAttribute('src');
  vid.load();
}

function startTrailerUrl(url) {
  const vid = document.getElementById('hero-video');
  if (!vid || !url || state.tab !== 'home' || state.isLaunching) return;
  if (currentTrailerUrl === url && (hlsInstance || vid.src)) return;
  currentTrailerUrl = url;

  if (url.includes('.m3u8') && window.Hls && window.Hls.isSupported()) {
    if (hlsInstance) { hlsInstance.destroy(); hlsInstance = null; }
    hlsInstance = new window.Hls({ enableWorker: true });
    hlsInstance.loadSource(url);
    hlsInstance.attachMedia(vid);
    hlsInstance.on(window.Hls.Events.MANIFEST_PARSED, () => {
      vid.play().then(() => vid.classList.add('active')).catch(() => {});
    });
  } else {
    vid.src = url;
    vid.play().then(() => vid.classList.add('active')).catch(() => {});
  }
}

function scheduleTrailer(g) {
  if (!state.settings.videoBackgrounds || !g?.trailerUrl || state.tab !== 'home' || state.isLaunching) {
    stopTrailer();
    return;
  }
  if (currentTrailerUrl === g.trailerUrl) return;

  stopTrailer();
  const targetUrl = g.trailerUrl;
  trailerTimer = setTimeout(() => {
    startTrailerUrl(targetUrl);
  }, 1400);
}

let achTimer = null;
let achLoadingGameId = null;
let themeLoadingGameId = null;

function renderHomeAchievements(g) {
  const box = document.getElementById('home-achievements');
  const countEl = document.getElementById('home-ach-count');
  const spinnerEl = document.getElementById('home-ach-spinner');
  const statusEl = document.getElementById('home-ach-status');
  const iconsEl = document.getElementById('home-ach-icons');

  box.classList.remove('hidden');
  const isLocal = g.source === 'Local' || g.source === 'Custom';
  const hasAch = g.totalAchievements > 0 || (g.achievements && g.achievements.length > 0);

  if (isLocal) {
    spinnerEl.classList.add('hidden');
    countEl.textContent = '';
    iconsEl.innerHTML = '';
    statusEl.textContent = 'Игра не из Steam / Epic / GOG';
    statusEl.classList.remove('hidden');
    return;
  }

  countEl.textContent = hasAch ? `${g.unlockedAchievements || 0} / ${g.totalAchievements || g.achievements.length}` : '';

  const list = (g.achievements || []).slice(0, 6);
  iconsEl.innerHTML = list.map(a => `
    <div class="home-ach-tile ${a.unlocked ? 'unlocked' : 'locked'}" title="${escapeHtml(a.name)}">
      ${a.iconUrl ? `<img src="${escapeHtml(a.iconUrl)}" alt="" />` : ''}
    </div>
  `).join('');

  if (g.totalAchievements > list.length) {
    const more = document.createElement('button');
    more.className = 'btn-glass small';
    more.textContent = `+${g.totalAchievements - list.length}`;
    more.addEventListener('click', () => openDetailsModal(g.id));
    iconsEl.appendChild(more);
  }

  if (!g.achievementsFetched && g.steamAppId && achLoadingGameId !== g.id) {
    achLoadingGameId = g.id;
    spinnerEl.classList.remove('hidden');
    statusEl.classList.add('hidden');
    if (achTimer) clearTimeout(achTimer);
    achTimer = setTimeout(() => {
      if (achLoadingGameId === g.id) {
        spinnerEl.classList.add('hidden');
        statusEl.textContent = 'Клиент Steam не найден';
        statusEl.classList.remove('hidden');
      }
    }, 5000);
    send('loadAchievements', { id: g.id });
  } else if (achLoadingGameId !== g.id) {
    spinnerEl.classList.add('hidden');
    if (g.achievementsFetched && !hasAch) {
      statusEl.textContent = 'У игры нет достижений';
      statusEl.classList.remove('hidden');
    } else if (g.achievementsFetched && g.unlockedAchievements === 0 && g.steamAppId) {
      statusEl.textContent = 'Клиент Steam не найден';
      statusEl.classList.remove('hidden');
    } else if (!g.steamAppId && !hasAch) {
      statusEl.textContent = 'У игры нет достижений';
      statusEl.classList.remove('hidden');
    } else {
      statusEl.classList.add('hidden');
    }
  }
}

function setHeroBackground(url, accent) {
  document.documentElement.style.setProperty('--accent', accent);
  document.documentElement.style.setProperty('--accent-glow', hexToRgba(accent, 0.42));

  if (state.currentHeroUrl === url) return;
  state.currentHeroUrl = url;

  const layerA = document.getElementById('hero-img-a');
  const layerB = document.getElementById('hero-img-b');
  const next = state.activeHeroLayer === 'a' ? layerB : layerA;
  const prev = state.activeHeroLayer === 'a' ? layerA : layerB;

  next.style.backgroundImage = url ? `url("${url}")` : 'none';
  next.classList.add('active');
  prev.classList.remove('active');
  state.activeHeroLayer = state.activeHeroLayer === 'a' ? 'b' : 'a';
}

function hexToRgba(hex, alpha) {
  const clean = (hex || '#3b82f6').replace('#', '');
  if (clean.length !== 6) return `rgba(59,130,246,${alpha})`;
  const r = parseInt(clean.slice(0, 2), 16);
  const g = parseInt(clean.slice(2, 4), 16);
  const b = parseInt(clean.slice(4, 6), 16);
  return `rgba(${r},${g},${b},${alpha})`;
}

function updateHomeActionFocus() {
  const btns = [
    document.getElementById('btn-play'),
    document.getElementById('btn-details'),
    document.getElementById('btn-fav')
  ];
  btns.forEach((b, i) => {
    b?.classList.toggle('focused', state.homeFocusRow === 'actions' && state.homeActionIdx === i);
  });
  const track = document.getElementById('carousel-track');
  track?.classList.toggle('unfocused', state.homeFocusRow !== 'carousel');
}

function renderGrid(containerId, list) {
  const grid = document.getElementById(containerId);
  grid.innerHTML = '';
  if (list.length === 0) {
    grid.innerHTML = '<div style="color:var(--text-muted);padding:24px;">Игры не найдены</div>';
    return;
  }

  list.forEach((g, idx) => {
    const card = document.createElement('div');
    card.className = 'grid-card' + (idx === state.gridIndex && (state.tab === 'library' || state.tab === 'favorites') ? ' focused' : '');
    const imgFile = g.coverFile || g.headerFile || g.iconFile;

    if (imgFile) {
      const img = document.createElement('img');
      img.src = cacheUrl(imgFile);
      img.alt = g.title;
      card.appendChild(img);
    }

    const overlay = document.createElement('div');
    overlay.className = 'grid-overlay';
    overlay.innerHTML = `
      <div class="grid-title">${escapeHtml(g.title)}</div>
      <div class="grid-sub">${escapeHtml(g.source)}${g.playTimeMinutes ? ` • ${Math.round(g.playTimeMinutes / 60)} ч.` : ''}</div>
    `;
    card.appendChild(overlay);

    card.addEventListener('click', () => {
      state.gridIndex = idx;
      openDetailsModal(g.id, card);
    });
    card.addEventListener('dblclick', () => launchGame(g.id));
    grid.appendChild(card);
  });
}

function renderSettings() {
  document.body.dataset.theme = state.settings.themePreset || 'ps5';
  const scale = state.settings.uiScale || 1;
  document.documentElement.style.zoom = String(scale);
  document.getElementById('set-sound-enabled').checked = state.settings.soundEnabled;
  const volPct = Math.round((state.settings.soundVolume ?? 0.7) * 100);
  document.getElementById('set-sound-volume').value = volPct;
  document.getElementById('set-volume-label').textContent = `${volPct}%`;
  document.getElementById('set-fullscreen').checked = state.settings.fullscreen;
  document.getElementById('set-controller-style').value = state.settings.controllerStyle || 'auto';
  document.getElementById('set-theme').value = state.settings.themePreset || 'ps5';
  document.getElementById('set-ui-scale').value = String(scale);
  document.getElementById('set-video-bg').checked = state.settings.videoBackgrounds !== false;
  document.getElementById('set-newyear').checked = !!state.settings.newYearMode;
  document.getElementById('set-autostart').checked = !!state.settings.autoStartWithWindows;

  const foldersEl = document.getElementById('custom-folders-list');
  foldersEl.innerHTML = '';
  (state.settings.customScanFolders || []).forEach(f => {
    const tag = document.createElement('span');
    tag.className = 'folder-tag';
    tag.innerHTML = `<span>${escapeHtml(f)}</span><button title="Удалить">✕</button>`;
    tag.querySelector('button').addEventListener('click', () => send('removeScanFolder', { folder: f }));
    foldersEl.appendChild(tag);
  });

  const emuEl = document.getElementById('emulators-list');
  if (emuEl) {
    emuEl.innerHTML = '';
    (state.settings.emulators || []).forEach(e => {
      const tag = document.createElement('span');
      tag.className = 'folder-tag';
      tag.innerHTML = `<span>🎮 ${escapeHtml(e.name)}</span><button title="Удалить">✕</button>`;
      tag.querySelector('button').addEventListener('click', () => send('removeEmulator', { id: e.id }));
      emuEl.appendChild(tag);
    });
  }
}

function renderHud() {
  const hud = document.getElementById('hud-hints');
  let style = state.settings.controllerStyle;
  if (style === 'auto') style = state.gpConnected ? state.detectedPadType : 'kb';

  const hints = style === 'ps'
    ? [['✕', 'Играть / Выбрать'], ['○', 'Назад'], ['□', 'Подробнее'], ['△', 'Избранное'], ['L1/R1', 'Вкладки'], ['Options', 'Меню']]
    : style === 'xbox'
      ? [['A', 'Играть / Выбрать'], ['B', 'Назад'], ['X', 'Подробнее'], ['Y', 'Избранное'], ['LB/RB', 'Вкладки'], ['Start', 'Меню']]
      : [['Enter', 'Играть / Выбрать'], ['Esc', 'Назад'], ['I', 'Подробнее'], ['F', 'Избранное'], ['Q / E', 'Вкладки'], ['P', 'Питание']];

  hud.innerHTML = hints.map(([k, lbl]) =>
    `<div class="hud-hint"><span class="hud-btn">${k}</span><span>${lbl}</span></div>`
  ).join('');
}

// ─── ACTIONS & MODALS ─────────────────────────────────────────────────────────
function switchTab(tabName) {
  if (!TABS.includes(tabName)) return;
  sound.playTab();
  if (tabName !== 'home') stopTrailer();
  state.tab = tabName;
  state.gridIndex = 0;

  document.querySelectorAll('.tab-btn').forEach(b => b.classList.toggle('active', b.dataset.tab === tabName));
  document.querySelectorAll('.view').forEach(v => v.classList.toggle('active', v.id === `view-${tabName}`));
  if (tabName === 'clients' && state.clientGames.length === 0) {
    loadClientLibrary(state.clientSource);
  }
  renderAll();
}

function loadClientLibrary(src) {
  state.clientSource = src;
  document.getElementById('clients-grid').innerHTML = '<div style="color:var(--text-muted);padding:24px;">Загрузка библиотеки аккаунта...</div>';
  send('loadClientLibrary', { source: src });
}

function renderClientGrid() {
  const grid = document.getElementById('clients-grid');
  if (!grid) return;
  const q = state.clientSearch.trim().toLowerCase();
  const list = state.clientGames.filter(g => !q || g.title.toLowerCase().includes(q));
  grid.innerHTML = '';
  if (list.length === 0) {
    grid.innerHTML = '<div style="color:var(--text-muted);padding:24px;">Игры не найдены</div>';
    return;
  }
  list.slice(0, 180).forEach(g => {
    const card = document.createElement('div');
    card.className = 'grid-card';
    if (g.coverUrl || g.headerUrl) {
      const img = document.createElement('img');
      img.src = g.coverUrl || g.headerUrl;
      img.alt = g.title;
      img.onerror = () => { if (g.headerUrl && img.src !== g.headerUrl) img.src = g.headerUrl; };
      card.appendChild(img);
    }
    const overlay = document.createElement('div');
    overlay.className = 'grid-overlay';
    overlay.innerHTML = `
      <div class="grid-title">${escapeHtml(g.title)}</div>
      <div class="grid-sub">${g.isInstalled ? 'Установлена ✔' : 'В аккаунте'}${g.hoursPlayed > 0 ? ` • ${g.hoursPlayed} ч.` : ''}</div>
    `;
    card.appendChild(overlay);
    card.addEventListener('click', () => openClientGameModal(g, card));
    grid.appendChild(card);
  });
}

let lastMorphCardEl = null;
let lastMorphImgSrc = '';
let isOpeningMorph = false;
let pendingModalExpands = [];

function animateCardToModal(cardEl, modalEl, imgSrc) {
  lastMorphCardEl = cardEl;
  lastMorphImgSrc = imgSrc || '';
  if (!cardEl || !modalEl || !imgSrc) return;
  const start = cardEl.getBoundingClientRect();
  const targetBox = modalEl.querySelector('.details-cover-box');
  if (!targetBox || start.width === 0) return;

  isOpeningMorph = true;
  pendingModalExpands = [];
  cardEl.style.opacity = '0';
  targetBox.style.opacity = '0';
  const end = targetBox.getBoundingClientRect();

  const clone = document.createElement('div');
  clone.className = 'morph-card';
  clone.style.left = `${start.left}px`;
  clone.style.top = `${start.top}px`;
  clone.style.width = `${start.width}px`;
  clone.style.height = `${start.height}px`;
  const img = document.createElement('img');
  img.src = imgSrc;
  clone.appendChild(img);
  document.body.appendChild(clone);

  requestAnimationFrame(() => {
    requestAnimationFrame(() => {
      clone.style.left = `${end.left}px`;
      clone.style.top = `${end.top}px`;
      clone.style.width = `${end.width}px`;
      clone.style.height = `${end.height}px`;
    });
  });

  setTimeout(() => {
    targetBox.style.opacity = '1';
    cardEl.style.opacity = '';
    clone.remove();
    isOpeningMorph = false;
    const queued = pendingModalExpands.splice(0);
    queued.forEach(fn => fn());
  }, 420);
}

function animateModalToCard(modalEl, onDone) {
  const cardEl = lastMorphCardEl;
  const imgSrc = lastMorphImgSrc;
  lastMorphCardEl = null;
  lastMorphImgSrc = '';

  const targetBox = modalEl?.querySelector('.details-cover-box');
  if (!cardEl || !document.body.contains(cardEl) || !targetBox || !imgSrc) {
    modalEl.classList.add('hidden');
    onDone?.();
    return;
  }

  const start = targetBox.getBoundingClientRect();
  const end = cardEl.getBoundingClientRect();
  if (start.width === 0 || end.width === 0) {
    modalEl.classList.add('hidden');
    onDone?.();
    return;
  }

  targetBox.style.opacity = '0';
  cardEl.style.opacity = '0';

  const clone = document.createElement('div');
  clone.className = 'morph-card';
  clone.style.left = `${start.left}px`;
  clone.style.top = `${start.top}px`;
  clone.style.width = `${start.width}px`;
  clone.style.height = `${start.height}px`;
  const img = document.createElement('img');
  img.src = imgSrc;
  clone.appendChild(img);
  document.body.appendChild(clone);

  modalEl.style.opacity = '0';
  modalEl.style.pointerEvents = 'none';

  requestAnimationFrame(() => {
    requestAnimationFrame(() => {
      clone.style.left = `${end.left}px`;
      clone.style.top = `${end.top}px`;
      clone.style.width = `${end.width}px`;
      clone.style.height = `${end.height}px`;
    });
  });

  setTimeout(() => {
    cardEl.style.opacity = '';
    clone.remove();
    modalEl.classList.add('hidden');
    modalEl.style.opacity = '';
    modalEl.style.pointerEvents = '';
    targetBox.style.opacity = '';
    onDone?.();
  }, 390);
}

function smoothExpandModal(modalSelector, updateFn) {
  if (isOpeningMorph) {
    pendingModalExpands.push(() => smoothExpandModal(modalSelector, updateFn));
    return;
  }
  updateFn();
}

function openClientGameModal(g, sourceCardEl = null) {
  sound.playConfirm();
  state.selectedClientGame = g;
  document.getElementById('cdet-title').textContent = g.title;
  const coverSrc = g.coverUrl || g.headerUrl || '';
  document.getElementById('cdet-cover').src = coverSrc;
  document.getElementById('cdet-meta').innerHTML = `<span class="meta-pill">${escapeHtml(g.source)}</span><span class="meta-pill">${g.isInstalled ? 'Установлена' : 'Не установлена'}</span>`;
  document.getElementById('cdet-desc').textContent = 'Загрузка описания и достижений...';
  document.getElementById('cdet-ach-box').classList.add('hidden');
  const dlBtn = document.getElementById('cdet-download');
  dlBtn.textContent = g.isInstalled ? 'Уже установлена (Проверить)' : 'Скачать игру';
  const addLibBtn = document.getElementById('cdet-add-library');
  if (addLibBtn) {
    const inLib = state.games.some(x =>
      (g.appId && x.steamAppId === g.appId) ||
      (x.title?.toLowerCase() === g.title?.toLowerCase() && x.source === g.source));
    addLibBtn.textContent = inLib ? '✔ В библиотеке' : '+ Добавить в библиотеку';
    addLibBtn.disabled = inLib;
  }
  const modalEl = document.getElementById('modal-client-game');
  modalEl.classList.remove('hidden');
  renderDriveSpaces();
  animateCardToModal(sourceCardEl, modalEl, coverSrc);
  send('loadClientGameDetails', { source: g.source, appId: g.appId, title: g.title });
}

const dlSpeedHistory = [];
let dlPeakSpeed = 0;
let dlActiveAppId = null;

function formatBytesSmart(bytes) {
  if (!bytes || bytes <= 0) return '0 МБ';
  const mb = bytes / (1024 * 1024);
  return mb >= 1024 ? `${(mb / 1024).toFixed(2)} ГБ` : `${mb.toFixed(1)} МБ`;
}

function formatEta(sec) {
  if (!sec || sec <= 0) return '';
  const h = Math.floor(sec / 3600);
  const m = Math.floor((sec % 3600) / 60);
  const s = sec % 60;
  const pad = n => String(n).padStart(2, '0');
  return h > 0 ? `Осталось ~${h}:${pad(m)}:${pad(s)}` : `Осталось ~${pad(m)}:${pad(s)}`;
}

function buildSparklineSvg(points) {
  const w = 210, h = 48;
  const maxVal = Math.max(5, ...points, dlPeakSpeed);
  const step = w / Math.max(1, points.length - 1);
  const coords = points.map((v, i) => {
    const x = (i * step).toFixed(1);
    const y = (h - 4 - (v / maxVal) * (h - 10)).toFixed(1);
    return [x, y];
  });
  const line = coords.map(([x, y], i) => `${i === 0 ? 'M' : 'L'}${x},${y}`).join(' ');
  const area = `${line} L${w},${h} L0,${h} Z`;
  return `
    <svg class="dl-sparkline" viewBox="0 0 ${w} ${h}" preserveAspectRatio="none">
      <defs>
        <linearGradient id="dlSpGrad" x1="0" y1="0" x2="0" y2="1">
          <stop offset="0%" stop-color="#38bdf8" stop-opacity="0.45" />
          <stop offset="100%" stop-color="#6366f1" stop-opacity="0.02" />
        </linearGradient>
      </defs>
      <path d="${area}" fill="url(#dlSpGrad)" />
      <path d="${line}" fill="none" stroke="#38bdf8" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" />
    </svg>`;
}

function dlPillClass(d) {
  if (d.status.includes('✔')) return 'done';
  if (d.isActive) return 'active';
  if (d.isPaused) return 'paused';
  return '';
}

let dlLastLayoutKey = '';

function formatGb(bytes) {
  if (!bytes || bytes <= 0) return '0 ГБ';
  const gb = bytes / (1024 * 1024 * 1024);
  return gb >= 100 ? `${gb.toFixed(0)} ГБ` : `${gb.toFixed(1)} ГБ`;
}

function renderDriveSpaces() {
  const drives = state.drives || [];
  const dlBar = document.getElementById('downloads-drives');
  if (dlBar) {
    if (drives.length === 0) {
      dlBar.innerHTML = '';
    } else {
      dlBar.innerHTML = drives.map(d => {
        const freeGb = d.freeBytes / (1024 * 1024 * 1024);
        const cls = freeGb < 10 ? 'crit' : freeGb < 30 ? 'warn' : '';
        return `
          <div class="dl-drive-chip ${cls}">
            <div class="dl-drive-top">
              <span class="dl-drive-name">${escapeHtml(d.name)}</span>
              <span class="dl-drive-free">${formatGb(d.freeBytes)} свободно</span>
              <span class="dl-drive-tot">из ${formatGb(d.totalBytes)}</span>
            </div>
            <div class="dl-drive-bar"><div class="dl-drive-bar-fill" style="width:${d.usedPct}%"></div></div>
          </div>`;
      }).join('');
    }
  }

  const cdetBox = document.getElementById('cdet-drives');
  if (cdetBox) {
    if (drives.length === 0) {
      cdetBox.innerHTML = '';
    } else {
      cdetBox.innerHTML = `<div class="cdet-drives-title">Свободно на дисках</div>` + drives.map(d => {
        const freeGb = d.freeBytes / (1024 * 1024 * 1024);
        const cls = freeGb < 10 ? 'crit' : freeGb < 30 ? 'warn' : '';
        return `<div class="cdet-drive-row ${cls}"><span>${escapeHtml(d.name)}${d.label ? ` (${escapeHtml(d.label)})` : ''}</span><strong>${formatGb(d.freeBytes)}</strong></div>`;
      }).join('');
    }
  }
}

function renderDownloads() {
  const container = document.getElementById('downloads-list');
  const badge = document.getElementById('dl-count');
  const summary = document.getElementById('downloads-summary');
  if (!container) return;

  const activeList = state.downloads.filter(d => !d.status.includes('✔'));
  const activeCount = activeList.length;
  badge.textContent = activeCount;
  badge.classList.toggle('hidden', activeCount === 0);

  const hero = state.downloads.find(d => d.isActive) || activeList[0] || state.downloads[0] || null;
  if (hero && hero.appId !== dlActiveAppId) {
    dlActiveAppId = hero.appId;
    dlSpeedHistory.length = 0;
    dlPeakSpeed = 0;
  }
  if (hero) {
    const spd = hero.speedMBps || 0;
    if (spd > dlPeakSpeed) dlPeakSpeed = spd;
    dlSpeedHistory.push(spd);
    if (dlSpeedHistory.length > 36) dlSpeedHistory.shift();
  }

  if (summary) {
    if (hero && hero.isActive) {
      summary.textContent = `Загружается: ${hero.title} · ${hero.speedMBps.toFixed(1)} МБ/с`;
    } else if (activeCount > 0) {
      summary.textContent = `В очереди или на паузе: ${activeCount}`;
    } else {
      summary.textContent = 'Мониторинг загрузок Steam в реальном времени';
    }
  }

  if (state.downloads.length === 0) {
    dlLastLayoutKey = 'empty';
    container.innerHTML = `
      <div class="dl-empty">
        <div style="font-size:18px;font-weight:600;color:var(--text);">Активных загрузок нет</div>
        <div>Выберите игру во вкладке «Библиотека клиента» и нажмите «Скачать»</div>
      </div>`;
    return;
  }

  const pts = dlSpeedHistory.length >= 2 ? dlSpeedHistory : [0, hero?.speedMBps || 0];
  const heroSize = hero.bytesToDownload > 0
    ? `${formatBytesSmart(hero.bytesDownloaded)} / ${formatBytesSmart(hero.bytesToDownload)}`
    : 'Подготовка файлов...';
  const etaStr = formatEta(hero.etaSeconds);
  const rest = state.downloads.filter(d => d.appId !== hero.appId);
  const layoutKey = [hero.appId, hero.isActive, hero.status, ...rest.map(d => `${d.appId}:${d.isActive}:${d.status}`)].join('|');

  if (layoutKey === dlLastLayoutKey && container.querySelector('.dl-hero')) {
    const sizeEl = container.querySelector('.dl-hero .dl-size-text');
    const pctEl = container.querySelector('.dl-hero .dl-pct');
    const barEl = container.querySelector('.dl-hero .dl-bar-fill');
    const spdEl = container.querySelector('.dl-hero .dl-speed-val');
    const peakEl = container.querySelector('.dl-hero .dl-speed-peak');
    const sparkWrap = container.querySelector('.dl-hero .dl-spark-wrap');
    if (sizeEl) sizeEl.textContent = `${heroSize}${etaStr ? ` · ${etaStr}` : ''}`;
    if (pctEl) pctEl.textContent = `${hero.progressPct.toFixed(1)}%`;
    if (barEl) barEl.style.width = `${hero.progressPct}%`;
    if (spdEl) spdEl.textContent = `${(hero.speedMBps || 0).toFixed(1)} МБ/с`;
    if (peakEl) peakEl.textContent = `Пик: ${dlPeakSpeed.toFixed(1)} МБ/с`;
    if (sparkWrap) sparkWrap.innerHTML = buildSparklineSvg(pts);

    rest.forEach(d => {
      const card = container.querySelector(`.dl-card[data-appid="${CSS.escape(d.appId)}"]`);
      if (!card) return;
      const st = d.bytesToDownload > 0 ? `${formatBytesSmart(d.bytesDownloaded)} / ${formatBytesSmart(d.bytesToDownload)}` : 'Подготовка...';
      const cSize = card.querySelector('.dl-card-size');
      const cPct = card.querySelector('.dl-card-pct');
      const cBar = card.querySelector('.dl-bar-fill');
      if (cSize) cSize.textContent = st;
      if (cPct) cPct.textContent = `${d.progressPct.toFixed(1)}%`;
      if (cBar) cBar.style.width = `${d.progressPct}%`;
    });
    return;
  }

  dlLastLayoutKey = layoutKey;
  let html = `
    <div class="dl-hero">
      <div class="dl-hero-bg" style="background-image:url('${escapeHtml(hero.headerUrl || '')}')"></div>
      <img class="dl-hero-cover" src="${escapeHtml(hero.headerUrl || '')}" alt="" onerror="this.style.opacity='0.2'" />
      <div class="dl-hero-main">
        <div class="dl-title-row">
          <div class="dl-title">${escapeHtml(hero.title)}</div>
          <span class="badge">${escapeHtml(hero.source)}</span>
          <span class="dl-status-pill ${dlPillClass(hero)}">${escapeHtml(hero.status)}</span>
        </div>
        <div class="dl-stats-row">
          <span class="dl-size-text">${heroSize}${etaStr ? ` · ${etaStr}` : ''}</span>
          <span class="dl-pct">${hero.progressPct.toFixed(1)}%</span>
        </div>
        <div class="dl-bar hero"><div class="dl-bar-fill" style="width:${hero.progressPct}%"></div></div>
        <div class="dl-actions">
          ${!hero.status.includes('✔') && !hero.isActive
            ? `<button class="btn-primary small focusable dl-resume-btn" data-appid="${escapeHtml(hero.appId)}">▶ Продолжить</button>`
            : ''}
        </div>
      </div>
      <div class="dl-telemetry">
        <div class="dl-speed-row">
          <span class="dl-speed-val">${(hero.speedMBps || 0).toFixed(1)} МБ/с</span>
          <span class="dl-speed-peak">Пик: ${dlPeakSpeed.toFixed(1)} МБ/с</span>
        </div>
        <div class="dl-spark-wrap">${buildSparklineSvg(pts)}</div>
      </div>
    </div>`;

  if (rest.length > 0) {
    html += `<div class="dl-section-label">Далее (${rest.length})</div><div class="dl-queue-list">`;
    html += rest.map(d => {
      const sizeText = d.bytesToDownload > 0
        ? `${formatBytesSmart(d.bytesDownloaded)} / ${formatBytesSmart(d.bytesToDownload)}`
        : 'Подготовка...';
      return `
        <div class="dl-card" data-appid="${escapeHtml(d.appId)}">
          <img class="dl-thumb" src="${escapeHtml(d.headerUrl || '')}" alt="" onerror="this.style.opacity='0.2'" />
          <div class="dl-info">
            <div class="dl-title-row" style="margin-bottom:4px;">
              <div class="dl-title">${escapeHtml(d.title)}</div>
              <span class="badge">${escapeHtml(d.source)}</span>
              <span class="dl-status-pill ${dlPillClass(d)}">${escapeHtml(d.status)}</span>
            </div>
            <div class="dl-meta">
              <span class="dl-card-size">${sizeText}</span>
              <span class="dl-card-pct">${d.progressPct.toFixed(1)}%</span>
            </div>
            <div class="dl-bar"><div class="dl-bar-fill" style="width:${d.progressPct}%"></div></div>
          </div>
          ${!d.status.includes('✔') && !d.isActive
            ? `<button class="btn-primary small focusable dl-resume-btn" data-appid="${escapeHtml(d.appId)}">▶ Продолжить</button>`
            : ''}
        </div>`;
    }).join('');
    html += '</div>';
  }

  container.innerHTML = html;
}

document.getElementById('downloads-list')?.addEventListener('click', ev => {
  const resumeBtn = ev.target.closest('.dl-resume-btn');
  if (resumeBtn) {
    sound.playConfirm();
    send('resumeDownload', { appId: resumeBtn.dataset.appid });
    return;
  }
  const pauseBtn = ev.target.closest('.dl-pause-btn');
  if (pauseBtn) {
    sound.playConfirm();
    send('openSteamDownloads');
  }
});

document.getElementById('btn-open-steam-dl')?.addEventListener('click', () => {
  sound.playConfirm();
  send('openSteamDownloads');
});

let launchBackTimer = null;

function cancelLaunchOverlay() {
  if (launchBackTimer) { clearTimeout(launchBackTimer); launchBackTimer = null; }
  state.isLaunching = false;
  document.body.classList.remove('launching');
  document.getElementById('btn-launch-back')?.classList.remove('visible');
  if (state.launchingGameId) {
    const idx = sortedHomeGames().findIndex(x => x.id === state.launchingGameId);
    if (idx >= 0) state.homeIndex = idx;
  }
  renderHome();
}

function launchGame(id) {
  const target = state.games.find(x => x.id === id);
  if (target && target.isInstalled === false) {
    sound.playConfirm();
    send('startClientDownload', {
      source: target.source || 'Steam',
      appId: target.steamAppId || '',
      installUri: target.installUri || ''
    });
    switchTab('downloads');
    return;
  }
  if ((state.runningGameIds || []).includes(id)) {
    sound.playError();
    return;
  }
  if (state.isLaunching) return;
  state.isLaunching = true;
  state.launchingGameId = id;
  stopTrailer();
  const g = state.games.find(x => x.id === id);
  if (g) {
    const heroFile = g.heroFile || g.headerFile || g.coverFile;
    if (heroFile) setHeroBackground(cacheUrl(heroFile), g.accentColor || '#3b82f6');

    const lLogo = document.getElementById('launch-logo');
    const lTitle = document.getElementById('launch-title');
    if (g.logoFile) {
      lLogo.src = cacheUrl(g.logoFile);
      lLogo.classList.remove('hidden');
      lTitle.classList.add('hidden');
    } else {
      lLogo.classList.add('hidden');
      lTitle.textContent = g.title;
      lTitle.classList.remove('hidden');
    }
  }
  const backBtn = document.getElementById('btn-launch-back');
  backBtn?.classList.remove('visible');
  if (launchBackTimer) clearTimeout(launchBackTimer);
  launchBackTimer = setTimeout(() => {
    if (state.isLaunching) backBtn?.classList.add('visible');
  }, 4000);

  document.body.classList.add('launching');
  sound.playLaunch();
  send('launchGame', { id });
}

document.getElementById('btn-launch-back')?.addEventListener('click', () => {
  sound.playBack();
  cancelLaunchOverlay();
});

function openDetailsModal(id, sourceCardEl = null) {
  const g = state.games.find(x => x.id === id);
  if (!g) return;
  sound.playConfirm();
  state.detailsGameId = id;

  document.getElementById('det-title-head').textContent = g.title;
  const cover = g.coverFile || g.headerFile || g.iconFile;
  const coverSrc = cover ? cacheUrl(cover) : '';
  document.getElementById('det-cover').src = coverSrc;

  const meta = document.getElementById('det-meta-info');
  meta.innerHTML = '';
  [g.source, g.developer, g.publisher, g.releaseDate, ...(g.genres || [])]
    .filter(Boolean)
    .forEach(t => {
      const s = document.createElement('span');
      s.className = 'meta-pill';
      s.textContent = t;
      meta.appendChild(s);
    });

  document.getElementById('det-description').textContent = g.description || g.shortDescription || 'Нет описания.';

  const achBox = document.getElementById('det-achievements-box');
  const achList = document.getElementById('det-ach-list');
  const achCount = document.getElementById('det-ach-count');
  const isLocal = g.source === 'Local' || g.source === 'Custom';
  achBox.classList.remove('hidden');
  if (isLocal) {
    achCount.textContent = '';
    achList.innerHTML = '<div style="color:var(--text-muted);font-size:13px;">Игра не из Steam / Epic / GOG</div>';
  } else if (g.totalAchievements > 0 || (g.achievements && g.achievements.length > 0)) {
    achCount.textContent = `${g.unlockedAchievements || 0} / ${g.totalAchievements || g.achievements.length}`;
    achList.innerHTML = (g.achievements || []).map(a => `
      <div class="ach-item ${a.unlocked ? 'unlocked' : 'locked'}">
        ${a.iconUrl ? `<img src="${escapeHtml(a.iconUrl)}" alt="" />` : ''}
        <div class="ach-info">
          <div class="ach-name" title="${escapeHtml(a.name)}">${escapeHtml(a.name)}</div>
          <div class="ach-desc" title="${escapeHtml(a.description || '')}">${escapeHtml(a.description || (a.unlocked ? (a.unlockDate || 'Получено') : 'Закрыто'))}</div>
        </div>
      </div>
    `).join('');
  } else {
    achCount.textContent = '0';
    achList.innerHTML = '<div style="color:var(--text-muted);font-size:13px;">У игры нет достижений</div>';
  }

  document.getElementById('det-input-status').value = g.playStatus || '';
  document.getElementById('det-input-rating').value = String(g.personalRating || 0);
  document.getElementById('det-input-notes').value = g.notes || '';
  document.getElementById('det-input-title').value = g.title || '';
  document.getElementById('det-input-exe').value = g.exePath || g.launchUri || '';
  document.getElementById('det-input-args').value = g.arguments || '';
  document.getElementById('det-steam-query').value = g.title || '';
  document.getElementById('det-steam-results').innerHTML = '';
  document.getElementById('det-gallery-box').classList.add('hidden');
  document.getElementById('det-news-box').classList.add('hidden');

  const modalEl = document.getElementById('modal-details');
  modalEl.classList.remove('hidden');
  animateCardToModal(sourceCardEl, modalEl, document.getElementById('det-cover').src);
  send('fetchDetailsExtras', { id });
}

function closeModals() {
  const det = document.getElementById('modal-details');
  const cdet = document.getElementById('modal-client-game');
  const pwr = document.getElementById('modal-power');
  const lb = document.getElementById('modal-lightbox');
  if (!lb.classList.contains('hidden')) {
    sound.playBack();
    lb.classList.add('hidden');
    return true;
  }
  if (!det.classList.contains('hidden')) {
    sound.playBack();
    animateModalToCard(det);
    return true;
  }
  if (!cdet.classList.contains('hidden')) {
    sound.playBack();
    animateModalToCard(cdet);
    return true;
  }
  const addM = document.getElementById('modal-add-game');
  if (addM && !addM.classList.contains('hidden')) {
    sound.playBack();
    addM.classList.add('hidden');
    return true;
  }
  if (!pwr.classList.contains('hidden')) {
    sound.playBack();
    pwr.classList.add('hidden');
    return true;
  }
  return false;
}

// ─── UNIVERSAL SPATIAL GAMEPAD NAVIGATION ─────────────────────────────────────
let gpFocusEl = null;
let libToolbarFocused = false;

function clearGpFocus() {
  if (gpFocusEl) {
    gpFocusEl.classList.remove('gp-focus');
    gpFocusEl = null;
  }
}

function setGpFocus(el) {
  clearGpFocus();
  if (!el) return;
  gpFocusEl = el;
  el.classList.add('gp-focus');
  el.scrollIntoView({ block: 'nearest', inline: 'nearest', behavior: 'smooth' });
}

function getFocusableElements(containerSelector) {
  const root = document.querySelector(containerSelector);
  if (!root) return [];
  return Array.from(root.querySelectorAll('button, input, select, .chip, .steam-res-item'))
    .filter(el => !el.disabled && el.offsetParent !== null && !el.closest('.hidden'));
}

function navigateSpatial(containerSelector, dir) {
  const els = getFocusableElements(containerSelector);
  if (els.length === 0) return false;

  if (!gpFocusEl || !els.includes(gpFocusEl)) {
    setGpFocus(els[0]);
    return true;
  }

  // Range slider left/right adjustment
  if (gpFocusEl.tagName === 'INPUT' && gpFocusEl.type === 'range' && (dir === 'left' || dir === 'right')) {
    const step = dir === 'right' ? 5 : -5;
    gpFocusEl.value = Math.max(0, Math.min(100, parseInt(gpFocusEl.value, 10) + step));
    gpFocusEl.dispatchEvent(new Event('input', { bubbles: true }));
    return true;
  }

  const cur = gpFocusEl.getBoundingClientRect();
  const cx = cur.left + cur.width / 2;
  const cy = cur.top + cur.height / 2;

  let best = null;
  let bestScore = Infinity;

  for (const el of els) {
    if (el === gpFocusEl) continue;
    const r = el.getBoundingClientRect();
    const ex = r.left + r.width / 2;
    const ey = r.top + r.height / 2;
    const dx = ex - cx;
    const dy = ey - cy;

    let valid = false;
    let primary = 0, secondary = 0;
    if (dir === 'right' && dx > 8) { valid = true; primary = dx; secondary = Math.abs(dy); }
    else if (dir === 'left' && dx < -8) { valid = true; primary = -dx; secondary = Math.abs(dy); }
    else if (dir === 'down' && dy > 8) { valid = true; primary = dy; secondary = Math.abs(dx); }
    else if (dir === 'up' && dy < -8) { valid = true; primary = -dy; secondary = Math.abs(dx); }

    if (!valid) continue;
    const score = primary + secondary * 2.5;
    if (score < bestScore) {
      bestScore = score;
      best = el;
    }
  }

  if (best) {
    setGpFocus(best);
    return true;
  }
  return false;
}

// ─── ON-SCREEN KEYBOARD (OSK) ─────────────────────────────────────────────────
const OSK_LAYOUTS = {
  ru: [
    ['1','2','3','4','5','6','7','8','9','0','⌫'],
    ['й','ц','у','к','е','н','г','ш','щ','з','х'],
    ['ф','ы','в','а','п','р','о','л','д','ж','э'],
    ['я','ч','с','м','и','т','ь','б','ю','-','_'],
    ['Очистить', 'Пробел', 'Готово']
  ],
  en: [
    ['1','2','3','4','5','6','7','8','9','0','⌫'],
    ['q','w','e','r','t','y','u','i','o','p','-'],
    ['a','s','d','f','g','h','j','k','l','_','.'],
    ['z','x','c','v','b','n','m','/','\\',':',' '],
    ['Очистить', 'Пробел', 'Готово']
  ]
};
let oskTargetInput = null;
let oskLang = 'ru';

function openOsk(inputEl) {
  oskTargetInput = inputEl;
  document.getElementById('osk-preview').value = inputEl.value || '';
  renderOskKeys();
  document.getElementById('modal-osk').classList.remove('hidden');
  setGpFocus(getFocusableElements('#modal-osk .osk-keys')[0]);
}

function closeOsk() {
  document.getElementById('modal-osk').classList.add('hidden');
  if (oskTargetInput) setGpFocus(oskTargetInput);
  oskTargetInput = null;
}

function renderOskKeys() {
  const container = document.getElementById('osk-keys');
  container.innerHTML = '';
  OSK_LAYOUTS[oskLang].forEach(row => {
    const rowEl = document.createElement('div');
    rowEl.className = 'osk-row';
    row.forEach(k => {
      const btn = document.createElement('button');
      btn.className = 'osk-key' + (k.length > 2 ? ' wide' : '') + (k === 'Готово' ? ' primary' : '');
      btn.textContent = k;
      btn.addEventListener('click', () => handleOskKey(k));
      rowEl.appendChild(btn);
    });
    container.appendChild(rowEl);
  });
}

function handleOskKey(k) {
  if (!oskTargetInput) return;
  sound.playNav();
  if (k === '⌫') {
    oskTargetInput.value = oskTargetInput.value.slice(0, -1);
  } else if (k === 'Очистить') {
    oskTargetInput.value = '';
  } else if (k === 'Пробел') {
    oskTargetInput.value += ' ';
  } else if (k === 'Готово') {
    closeOsk();
    return;
  } else {
    oskTargetInput.value += k;
  }
  document.getElementById('osk-preview').value = oskTargetInput.value;
  oskTargetInput.dispatchEvent(new Event('input', { bubbles: true }));
}

document.getElementById('osk-lang').addEventListener('click', () => {
  oskLang = oskLang === 'ru' ? 'en' : 'ru';
  renderOskKeys();
});

function activateGpFocus() {
  if (!gpFocusEl) return;
  sound.playConfirm();
  if (gpFocusEl.tagName === 'SELECT') {
    gpFocusEl.selectedIndex = (gpFocusEl.selectedIndex + 1) % gpFocusEl.options.length;
    gpFocusEl.dispatchEvent(new Event('change', { bubbles: true }));
  } else if (gpFocusEl.tagName === 'INPUT' && gpFocusEl.type === 'checkbox') {
    gpFocusEl.checked = !gpFocusEl.checked;
    gpFocusEl.dispatchEvent(new Event('change', { bubbles: true }));
  } else if (gpFocusEl.tagName === 'INPUT' && (gpFocusEl.type === 'text' || !gpFocusEl.type) && !gpFocusEl.readOnly) {
    openOsk(gpFocusEl);
  } else {
    gpFocusEl.click();
  }
}

// ─── INPUT NAVIGATION ─────────────────────────────────────────────────────────
function handleInputAction(act) {
  if (state.isLaunching) return;
  if (!document.getElementById('boot-splash').classList.contains('hidden')) {
    if (act === 'confirm' || act === 'back') closeBootSplash();
    return;
  }
  const onbOpen = !document.getElementById('modal-onboarding').classList.contains('hidden');
  const oskOpen = !document.getElementById('modal-osk').classList.contains('hidden');
  const powerOpen = !document.getElementById('modal-power').classList.contains('hidden');
  const addOpen = !document.getElementById('modal-add-game').classList.contains('hidden');
  const detailsOpen = !document.getElementById('modal-details').classList.contains('hidden');

  if (onbOpen) {
    if (['left', 'right', 'up', 'down'].includes(act)) {
      if (navigateSpatial('#modal-onboarding', act)) sound.playNav();
    } else if (act === 'confirm') activateGpFocus();
    return;
  }

  if (oskOpen) {
    if (act === 'back') { sound.playBack(); closeOsk(); }
    else if (['left', 'right', 'up', 'down'].includes(act)) {
      if (navigateSpatial('#modal-osk', act)) sound.playNav();
    } else if (act === 'confirm') activateGpFocus();
    else if (act === 'details') handleOskKey('⌫');
    else if (act === 'favorite') handleOskKey('Пробел');
    return;
  }

  if (act === 'menu') {
    if (addOpen) {
    if (['left', 'right', 'up', 'down'].includes(act)) {
      if (navigateSpatial('#modal-add-game', act)) sound.playNav();
    } else if (act === 'confirm') {
      activateGpFocus();
    }
    return;
  }

  if (powerOpen) { closeModals(); clearGpFocus(); }
    else {
      sound.playConfirm();
      document.getElementById('modal-power').classList.remove('hidden');
      setGpFocus(getFocusableElements('#modal-power')[0]);
    }
    return;
  }

  if (act === 'back') {
    if (closeModals()) { clearGpFocus(); return; }
    if (state.tab !== 'home') {
      clearGpFocus();
      libToolbarFocused = false;
      switchTab('home');
      return;
    }
    if (state.homeFocusRow === 'actions' || state.homeFocusRow === 'topbar') {
      sound.playBack();
      state.homeFocusRow = 'carousel';
      clearGpFocus();
      updateHomeActionFocus();
    }
    return;
  }

  if (addOpen) {
    if (['left', 'right', 'up', 'down'].includes(act)) {
      if (navigateSpatial('#modal-add-game', act)) sound.playNav();
    } else if (act === 'confirm') {
      activateGpFocus();
    }
    return;
  }

  if (powerOpen) {
    if (['left', 'right', 'up', 'down'].includes(act)) {
      if (navigateSpatial('#modal-power', act)) sound.playNav();
    } else if (act === 'confirm') {
      activateGpFocus();
    }
    return;
  }

  if (detailsOpen) {
    if (['left', 'right', 'up', 'down'].includes(act)) {
      if (navigateSpatial('#modal-details', act)) sound.playNav();
    } else if (act === 'confirm') {
      activateGpFocus();
    }
    return;
  }

  if (act === 'tabNext' || act === 'tabPrev') {
    clearGpFocus();
    libToolbarFocused = false;
    const idx = TABS.indexOf(state.tab);
    const next = act === 'tabNext' ? (idx + 1) % TABS.length : (idx - 1 + TABS.length) % TABS.length;
    switchTab(TABS[next]);
    if (TABS[next] === 'settings') setGpFocus(getFocusableElements('#view-settings')[0]);
    return;
  }

  if (state.tab === 'settings') {
    if (['left', 'right', 'up', 'down'].includes(act)) {
      if (navigateSpatial('#view-settings', act)) sound.playNav();
    } else if (act === 'confirm') {
      activateGpFocus();
    }
    return;
  }

  if (state.tab === 'home') {
    const list = sortedHomeGames();
    if (list.length === 0) {
      if (['left', 'right', 'up', 'down'].includes(act)) {
        if (navigateSpatial('#home-empty', act)) sound.playNav();
      } else if (act === 'confirm') {
        activateGpFocus();
      }
      return;
    }

    if (state.homeFocusRow === 'topbar') {
      if (act === 'down') {
        sound.playNav();
        state.homeFocusRow = 'carousel';
        clearGpFocus();
        updateHomeActionFocus();
      } else if (act === 'left' || act === 'right') {
        if (navigateSpatial('#topbar', act)) sound.playNav();
      } else if (act === 'confirm') {
        activateGpFocus();
      }
      return;
    }

    if (state.homeFocusRow === 'carousel') {
      if (act === 'left' && state.homeIndex > 0) {
        sound.playNav(); state.homeIndex--; renderHome();
      } else if (act === 'right' && state.homeIndex < list.length) {
        sound.playNav(); state.homeIndex++; renderHome();
      } else if (act === 'up') {
        sound.playNav(); state.homeFocusRow = 'topbar'; updateHomeActionFocus(); setGpFocus(document.getElementById('btn-scan-quick'));
      } else if (act === 'down') {
        sound.playNav(); state.homeFocusRow = 'actions'; state.homeActionIdx = 0; updateHomeActionFocus();
      } else if (act === 'confirm') {
        if (state.homeIndex === list.length) {
          sound.playConfirm();
          openAddGameModal();
        } else {
          launchGame(list[state.homeIndex].id);
        }
      } else if (act === 'details' && state.homeIndex < list.length) {
        openDetailsModal(list[state.homeIndex].id);
        setGpFocus(getFocusableElements('#modal-details')[0]);
      } else if (act === 'favorite' && state.homeIndex < list.length) {
        sound.playConfirm();
        send('toggleFavorite', { id: list[state.homeIndex].id });
      }
    } else {
      if (act === 'up') {
        sound.playNav(); state.homeFocusRow = 'carousel'; updateHomeActionFocus();
      } else if (act === 'left' && state.homeActionIdx > 0) {
        sound.playNav(); state.homeActionIdx--; updateHomeActionFocus();
      } else if (act === 'right' && state.homeActionIdx < 2) {
        sound.playNav(); state.homeActionIdx++; updateHomeActionFocus();
      } else if (act === 'confirm') {
        const g = list[state.homeIndex];
        if (state.homeActionIdx === 0) launchGame(g.id);
        else if (state.homeActionIdx === 1) {
          openDetailsModal(g.id);
          setGpFocus(getFocusableElements('#modal-details')[0]);
        }
        else { sound.playConfirm(); send('toggleFavorite', { id: g.id }); }
      }
    }
  } else if (state.tab === 'library' || state.tab === 'favorites' || state.tab === 'emulators') {
    const hasToolbar = state.tab === 'library' || state.tab === 'emulators';
    const tbSel = state.tab === 'emulators' ? '#view-emulators .library-toolbar' : '#view-library .library-toolbar';
    if (hasToolbar && libToolbarFocused) {
      if (act === 'down') {
        sound.playNav();
        libToolbarFocused = false;
        clearGpFocus();
        if (state.tab === 'emulators') renderGrid('emulators-grid', emulatorGames());
        else renderGrid('library-grid', filteredLibraryGames(false));
      } else if (act === 'left' || act === 'right') {
        if (navigateSpatial(tbSel, act)) sound.playNav();
      } else if (act === 'confirm') {
        activateGpFocus();
      }
      return;
    }

    const list = state.tab === 'emulators' ? emulatorGames() : filteredLibraryGames(state.tab === 'favorites');
    if (list.length === 0) {
      if (hasToolbar && act === 'up') {
        sound.playNav(); libToolbarFocused = true;
        setGpFocus(getFocusableElements(tbSel)[0]);
      }
      return;
    }
    const cols = Math.max(1, Math.floor((window.innerWidth - 96) / 217));

    if (act === 'left' && state.gridIndex > 0) { sound.playNav(); state.gridIndex--; }
    else if (act === 'right' && state.gridIndex < list.length - 1) { sound.playNav(); state.gridIndex++; }
    else if (act === 'up') {
      if (state.gridIndex - cols >= 0) { sound.playNav(); state.gridIndex -= cols; }
      else if (hasToolbar) {
        sound.playNav(); libToolbarFocused = true;
        setGpFocus(getFocusableElements(tbSel)[0]);
        return;
      }
    }
    else if (act === 'down' && state.gridIndex + cols < list.length) { sound.playNav(); state.gridIndex += cols; }
    else if (act === 'confirm') { launchGame(list[state.gridIndex].id); return; }
    else if (act === 'details') {
      openDetailsModal(list[state.gridIndex].id);
      setGpFocus(getFocusableElements('#modal-details')[0]);
      return;
    }
    else if (act === 'favorite') { sound.playConfirm(); send('toggleFavorite', { id: list[state.gridIndex].id }); return; }

    const gridId = state.tab === 'favorites' ? 'favorites-grid' : state.tab === 'emulators' ? 'emulators-grid' : 'library-grid';
    renderGrid(gridId, list);
    document.querySelector(`#${gridId} .grid-card.focused`)?.scrollIntoView({ block: 'nearest', behavior: 'smooth' });
  }
}

const inputMgr = new InputManager(handleInputAction, (connected, padType) => {
  state.gpConnected = connected;
  state.detectedPadType = padType;
  const ind = document.getElementById('gamepad-indicator');
  ind.classList.toggle('connected', connected);
  ind.classList.toggle('disconnected', !connected);
  document.getElementById('gamepad-status-text').textContent = connected ? 'Геймпад подключён' : 'Клавиатура';
  renderHud();
});

// ─── BRIDGE EVENTS ────────────────────────────────────────────────────────────
window.chrome?.webview?.addEventListener('message', (ev) => {
  const { type, payload } = ev.data;
  switch (type) {
    case 'initData':
      state.games = payload.games || [];
      state.settings = { ...state.settings, ...(payload.settings || {}) };
      state.runningGameIds = payload.runningGameIds || [];
      state.drives = payload.drives || [];
      sound.setConfig(state.settings.soundEnabled, state.settings.soundVolume);
      renderDriveSpaces();
      updateNewYearMode();
      renderAll();
      playBootSplash(() => {
        if (!state.settings.onboardingCompleted) openOnboardingWizard();
      });
      break;

    case 'gamesUpdated':
      state.games = payload || [];
      if (state.isLaunching) break;
      renderAll();
      if (state.detailsGameId && !document.getElementById('modal-details').classList.contains('hidden')) {
        openDetailsModal(state.detailsGameId);
      }
      break;

    case 'settingsUpdated':
      state.settings = { ...state.settings, ...(payload || {}) };
      sound.setConfig(state.settings.soundEnabled, state.settings.soundVolume);
      renderSettings();
      renderHud();
      break;

    case 'themeReady': {
      themeLoadingGameId = null;
      if (state.isLaunching) break;
      const cur = sortedHomeGames()[state.homeIndex];
      if (state.tab === 'home' && cur && cur.id === payload?.id && payload?.themeFile) {
        sound.playGameMusic(cacheUrl(payload.themeFile));
      }
      break;
    }

    case 'trailerReady': {
      trailerLoadingGameId = null;
      if (state.isLaunching || !state.settings.videoBackgrounds) break;
      const cur = sortedHomeGames()[state.homeIndex];
      if (state.tab === 'home' && cur && cur.id === payload?.id && payload?.trailerUrl) {
        startTrailerUrl(payload.trailerUrl);
      }
      break;
    }

    case 'runningGamesUpdated': {
      const next = payload || [];
      const prevKey = (state.runningGameIds || []).join(',');
      const nextKey = next.join(',');
      if (prevKey !== nextKey) {
        state.runningGameIds = next;
        if (state.tab === 'home') {
          const cur = sortedHomeGames()[state.homeIndex];
          if (cur) updateHeroInfo(cur);
        }
      }
      break;
    }

    case 'launchOverlayOff':
      cancelLaunchOverlay();
      break;

    case 'launchEnded':
      cancelLaunchOverlay();
      renderAll();
      break;

    case 'musicPause':
      sound.pauseForMinimize();
      break;

    case 'musicResume':
      sound.resumeFromMinimize();
      break;

    case 'achievementsStatus': {
      if (achTimer) { clearTimeout(achTimer); achTimer = null; }
      achLoadingGameId = null;
      const spinnerEl = document.getElementById('home-ach-spinner');
      const statusEl = document.getElementById('home-ach-status');
      spinnerEl.classList.add('hidden');
      if (!payload?.steamFound) {
        statusEl.textContent = payload?.message || 'Клиент Steam не найден';
        statusEl.classList.remove('hidden');
      } else {
        statusEl.classList.add('hidden');
      }
      break;
    }

    case 'xinput':
      inputMgr.handleXInput(payload);
      {
        const batPill = document.getElementById('gp-battery-pill');
        const batText = document.getElementById('gp-battery-text');
        if (payload?.connected && payload.batteryPercent >= 0) {
          batPill.classList.remove('hidden');
          batText.textContent = payload.isWired ? '🔌 Кабель' : `🔋 ${payload.batteryPercent}%`;
        } else {
          batPill.classList.add('hidden');
        }
      }
      break;

    case 'systemInfo':
      if (payload && payload.volume >= 0) {
        document.getElementById('sys-volume-text').textContent = `${payload.volume}%`;
      }
      break;

    case 'scanProgress': {
      const toast = document.getElementById('scan-toast');
      toast.classList.remove('hidden');
      document.getElementById('scan-toast-msg').textContent = payload.message || 'Сканирование...';
      const pct = payload.total > 0 ? Math.round((payload.current / payload.total) * 100) : 30;
      document.getElementById('scan-progress-fill').style.width = `${pct}%`;
      break;
    }

    case 'scanDone':
      sound.playScanDone();
      document.getElementById('scan-toast').classList.add('hidden');
      break;

    case 'status':
      document.getElementById('scan-toast').classList.remove('hidden');
      document.getElementById('scan-toast-msg').textContent = payload;
      document.getElementById('scan-progress-fill').style.width = '65%';
      break;

    case 'statusDone':
      sound.playScanDone();
      document.getElementById('scan-toast').classList.add('hidden');
      break;

    case 'statusError':
      sound.playError();
      document.getElementById('scan-toast').classList.add('hidden');
      alert(payload);
      break;

    case 'clientLibraryData':
      if (payload) {
        state.clientGames = payload.games || [];
        document.getElementById('clients-note').textContent = payload.note || '';
        renderClientGrid();
      }
      break;

    case 'clientGameDetails':
      if (payload && state.selectedClientGame?.appId === payload.appId) {
        smoothExpandModal('#modal-client-game', () => {
          document.getElementById('cdet-desc').textContent = payload.description || 'Описание отсутствует.';
          const meta = document.getElementById('cdet-meta');
          [payload.developer, payload.releaseDate, ...(payload.genres || [])].filter(Boolean).forEach(t => {
            const s = document.createElement('span');
            s.className = 'meta-pill';
            s.textContent = t;
            meta.appendChild(s);
          });
          const achBox = document.getElementById('cdet-ach-box');
          const achList = document.getElementById('cdet-ach-list');
          if (payload.totalAchievements > 0 || (payload.achievements && payload.achievements.length > 0)) {
            achBox.classList.remove('hidden');
            document.getElementById('cdet-ach-count').textContent = `${payload.unlockedAchievements || 0} / ${payload.totalAchievements || payload.achievements.length}`;
            achList.innerHTML = (payload.achievements || []).map(a => `
              <div class="ach-item ${a.unlocked ? 'unlocked' : 'locked'}">
                ${a.iconUrl ? `<img src="${escapeHtml(a.iconUrl)}" alt="" />` : ''}
                <div class="ach-info">
                  <div class="ach-name">${escapeHtml(a.name)}</div>
                  <div class="ach-desc">${escapeHtml(a.description || (a.unlocked ? 'Получено' : 'Закрыто'))}</div>
                </div>
              </div>
            `).join('');
          }
        });
      }
      break;

    case 'downloadsUpdated':
      state.downloads = payload || [];
      renderDownloads();
      break;

    case 'drivesUpdated':
      state.drives = payload || [];
      renderDriveSpaces();
      break;

    case 'detailsExtras': {
      if (payload?.id !== state.detailsGameId) break;
      smoothExpandModal('#modal-details', () => {
        const gBox = document.getElementById('det-gallery-box');
        const gList = document.getElementById('det-gallery-list');
        const shots = payload.screenshots || [];
        if (shots.length > 0) {
          gBox.classList.remove('hidden');
          gList.innerHTML = '';
          shots.forEach(url => {
            const img = document.createElement('img');
            img.className = 'gallery-thumb';
            img.src = url;
            img.addEventListener('click', () => {
              document.getElementById('lightbox-img').src = url;
              document.getElementById('modal-lightbox').classList.remove('hidden');
            });
            gList.appendChild(img);
          });
        }

        const nBox = document.getElementById('det-news-box');
        const nList = document.getElementById('det-news-list');
        const news = payload.news || [];
        if (news.length > 0) {
          nBox.classList.remove('hidden');
          nList.innerHTML = news.map(n => `
            <div class="news-item">
              <div class="news-date">${escapeHtml(n.date)}</div>
              <div class="news-title">${escapeHtml(n.title)}</div>
              <div class="news-summary">${escapeHtml(n.summary)}</div>
            </div>
          `).join('');
        }
      });
      break;
    }

    case 'steamSearchResults': {
      const box = document.getElementById('det-steam-results');
      box.innerHTML = '';
      (payload || []).forEach(r => {
        const row = document.createElement('div');
        row.className = 'steam-res-item';
        const safeImg = safeHttpUrl(r.tinyImage);
        row.innerHTML = `
          <div class="steam-res-left">
            ${safeImg ? `<img src="${escapeHtml(safeImg)}" alt="" />` : ''}
            <span>${escapeHtml(r.name)}</span>
          </div>
          <span class="meta-pill">Выбрать</span>
        `;
        row.addEventListener('click', () => {
          sound.playConfirm();
          send('applySteamId', { id: state.detailsGameId, appId: r.appId });
        });
        box.appendChild(row);
      });
      break;
    }
  }
});

// ─── DOM LISTENERS ────────────────────────────────────────────────────────────
document.querySelectorAll('.tab-btn').forEach(b => b.addEventListener('click', () => switchTab(b.dataset.tab)));
document.getElementById('btn-scan-quick').addEventListener('click', () => { sound.playConfirm(); send('scanGames'); });
document.getElementById('btn-empty-scan').addEventListener('click', () => { sound.playConfirm(); send('scanGames'); });
document.getElementById('btn-empty-add').addEventListener('click', () => { sound.playConfirm(); send('addCustomGame'); });
document.getElementById('btn-add-game').addEventListener('click', () => { sound.playConfirm(); send('addCustomGame'); });

document.getElementById('btn-play').addEventListener('click', () => {
  const g = sortedHomeGames()[state.homeIndex];
  if (g) launchGame(g.id);
});
document.getElementById('btn-details').addEventListener('click', () => {
  const g = sortedHomeGames()[state.homeIndex];
  if (g) openDetailsModal(g.id);
});
document.getElementById('btn-fav').addEventListener('click', () => {
  const g = sortedHomeGames()[state.homeIndex];
  if (g) { sound.playConfirm(); send('toggleFavorite', { id: g.id }); }
});

document.querySelectorAll('#library-filters .chip').forEach(c => {
  c.addEventListener('click', () => {
    sound.playNav();
    document.querySelectorAll('#library-filters .chip').forEach(x => x.classList.remove('active'));
    c.classList.add('active');
    state.libFilter = c.dataset.filter;
    state.gridIndex = 0;
    renderGrid('library-grid', filteredLibraryGames(false));
  });
});

document.getElementById('library-search').addEventListener('input', (e) => {
  state.libSearch = e.target.value;
  state.gridIndex = 0;
  renderGrid('library-grid', filteredLibraryGames(false));
});

document.getElementById('library-sort').addEventListener('change', (e) => {
  state.libSort = e.target.value;
  renderGrid('library-grid', filteredLibraryGames(false));
});

// Details Modal
document.querySelectorAll('.det-subtab').forEach(tab => {
  tab.addEventListener('click', () => {
    sound.playTab();
    smoothExpandModal('#modal-details', () => {
      document.querySelectorAll('.det-subtab').forEach(t => t.classList.remove('active'));
      document.querySelectorAll('.det-pane').forEach(p => p.classList.remove('active'));
      tab.classList.add('active');
      document.getElementById(`det-pane-${tab.dataset.dettab}`)?.classList.add('active');
    });
  });
});

document.getElementById('det-close').addEventListener('click', closeModals);
document.getElementById('det-open-folder').addEventListener('click', () => send('openFolder', { id: state.detailsGameId }));
document.getElementById('det-pick-cover').addEventListener('click', () => send('pickImage', { id: state.detailsGameId, kind: 'cover' }));
document.getElementById('det-pick-hero').addEventListener('click', () => send('pickImage', { id: state.detailsGameId, kind: 'hero' }));
document.getElementById('det-pick-logo').addEventListener('click', () => send('pickImage', { id: state.detailsGameId, kind: 'logo' }));
document.getElementById('det-pick-exe').addEventListener('click', () => { sound.playConfirm(); send('pickExeForGame', { id: state.detailsGameId }); });
document.getElementById('det-refresh-meta').addEventListener('click', () => { sound.playConfirm(); send('fetchSingleMetadata', { id: state.detailsGameId }); });
document.getElementById('det-delete').addEventListener('click', () => {
  sound.playBack();
  send('deleteGame', { id: state.detailsGameId });
  closeModals();
});
document.getElementById('modal-lightbox').addEventListener('click', () => {
  document.getElementById('modal-lightbox').classList.add('hidden');
});
function saveDetailsChanges() {
  const g = state.games.find(x => x.id === state.detailsGameId);
  if (!g) return;
  sound.playConfirm();
  const updated = {
    ...g,
    title: document.getElementById('det-input-title').value.trim() || g.title,
    exePath: document.getElementById('det-input-exe').value.trim(),
    arguments: document.getElementById('det-input-args').value.trim(),
    playStatus: document.getElementById('det-input-status').value,
    personalRating: parseInt(document.getElementById('det-input-rating').value, 10) || 0,
    notes: document.getElementById('det-input-notes').value.trim()
  };
  send('updateGame', updated);
}
document.getElementById('det-save').addEventListener('click', saveDetailsChanges);
document.getElementById('det-save-notes').addEventListener('click', saveDetailsChanges);
document.getElementById('det-steam-search-btn').addEventListener('click', () => {
  const q = document.getElementById('det-steam-query').value.trim();
  if (q) send('searchSteam', { query: q });
});

// Settings
document.getElementById('set-scan-now').addEventListener('click', () => { sound.playConfirm(); send('scanGames'); });
document.getElementById('set-fetch-meta').addEventListener('click', () => { sound.playConfirm(); send('fetchAllMetadata'); });
document.getElementById('set-add-exe').addEventListener('click', () => { sound.playConfirm(); send('addCustomGame'); });
document.getElementById('set-add-folder').addEventListener('click', () => { sound.playConfirm(); send('addScanFolder'); });
document.getElementById('set-add-emu').addEventListener('click', () => { sound.playConfirm(); send('addEmulator'); });
document.getElementById('set-scan-emu').addEventListener('click', () => { sound.playConfirm(); send('scanEmulators'); });
document.getElementById('set-export-backup').addEventListener('click', () => { sound.playConfirm(); send('exportBackup'); });
document.getElementById('set-import-backup').addEventListener('click', () => { sound.playConfirm(); send('importBackup'); });

// Client Library & Downloads
document.querySelectorAll('#client-sources .chip').forEach(c => {
  c.addEventListener('click', () => {
    sound.playNav();
    document.querySelectorAll('#client-sources .chip').forEach(x => x.classList.remove('active'));
    c.classList.add('active');
    loadClientLibrary(c.dataset.csrc);
  });
});
document.getElementById('clients-search').addEventListener('input', (e) => {
  state.clientSearch = e.target.value;
  renderClientGrid();
});
document.getElementById('btn-clients-refresh').addEventListener('click', () => {
  sound.playConfirm();
  loadClientLibrary(state.clientSource);
});
document.getElementById('cdet-close').addEventListener('click', closeModals);
document.getElementById('cdet-download').addEventListener('click', () => {
  const g = state.selectedClientGame;
  if (!g) return;
  sound.playConfirm();
  send('startClientDownload', { source: g.source, appId: g.appId, installUri: g.installUri });
  closeModals();
  switchTab('downloads');
});

function saveCurrentSettings() {
  const next = {
    ...state.settings,
    soundEnabled: document.getElementById('set-sound-enabled').checked,
    soundVolume: parseInt(document.getElementById('set-sound-volume').value, 10) / 100,
    fullscreen: document.getElementById('set-fullscreen').checked,
    controllerStyle: document.getElementById('set-controller-style').value,
    themePreset: document.getElementById('set-theme').value,
    uiScale: parseFloat(document.getElementById('set-ui-scale').value) || 1,
    videoBackgrounds: document.getElementById('set-video-bg').checked,
    newYearMode: document.getElementById('set-newyear').checked,
    autoStartWithWindows: document.getElementById('set-autostart').checked
  };
  document.body.dataset.theme = next.themePreset;
  document.documentElement.style.zoom = String(next.uiScale);
  if (!next.videoBackgrounds) stopTrailer();
  state.settings.newYearMode = next.newYearMode;
  updateNewYearMode();
  send('saveSettings', next);
}

let bootDoneCb = null;
let bootSafetyTimer = null;
let bootRaf = null;

function playBootChord() {
  if (!state.settings.soundEnabled) return;
  try {
    const AudioCtx = window.AudioContext || window.webkitAudioContext;
    if (!AudioCtx) return;
    const ctx = new AudioCtx();
    const vol = Math.min(1, Math.max(0.05, state.settings.soundVolume ?? 0.7)) * 0.22;
    const master = ctx.createGain();
    const filter = ctx.createBiquadFilter();
    filter.type = 'lowpass';
    filter.frequency.setValueAtTime(320, ctx.currentTime);
    filter.frequency.exponentialRampToValueAtTime(2400, ctx.currentTime + 1.4);
    filter.frequency.exponentialRampToValueAtTime(650, ctx.currentTime + 3.8);
    master.gain.setValueAtTime(0.0001, ctx.currentTime);
    master.gain.linearRampToValueAtTime(vol, ctx.currentTime + 0.55);
    master.gain.exponentialRampToValueAtTime(0.0001, ctx.currentTime + 4.0);
    filter.connect(master);
    master.connect(ctx.destination);

    // Warm Xbox-One-inspired synth chord (C2 sub + G2 + D3 + E3 + B3)
    const freqs = [65.41, 130.81, 196.0, 293.66, 329.63, 493.88];
    freqs.forEach((f, idx) => {
      const osc = ctx.createOscillator();
      osc.type = idx < 2 ? 'sine' : 'triangle';
      osc.frequency.setValueAtTime(f, ctx.currentTime);
      const g = ctx.createGain();
      g.gain.value = idx === 0 ? 0.5 : (0.28 / (idx + 0.5));
      osc.connect(g);
      g.connect(filter);
      osc.start(ctx.currentTime + idx * 0.04);
      osc.stop(ctx.currentTime + 4.1);
    });
    setTimeout(() => ctx.close().catch(() => {}), 4300);
  } catch { }
}

function closeBootSplash() {
  const box = document.getElementById('boot-splash');
  if (bootSafetyTimer) { clearTimeout(bootSafetyTimer); bootSafetyTimer = null; }
  if (!box || box.classList.contains('hidden')) return;
  box.classList.add('fade-out');
  setTimeout(() => {
    if (bootRaf) { cancelAnimationFrame(bootRaf); bootRaf = null; }
    box.classList.remove('playing', 'fade-out');
    box.classList.add('hidden');
    const cb = bootDoneCb;
    bootDoneCb = null;
    cb?.();
  }, 600);
}

function playBootSplash(onDone) {
  const box = document.getElementById('boot-splash');
  const canvas = document.getElementById('boot-particles');
  if (!box) { onDone?.(); return; }
  bootDoneCb = onDone || null;
  box.classList.remove('hidden', 'fade-out', 'playing');
  void box.offsetWidth;
  box.classList.add('playing');
  playBootChord();

  if (canvas) {
    const ctx = canvas.getContext('2d');
    const w = canvas.width = window.innerWidth;
    const h = canvas.height = window.innerHeight;
    const cx = w / 2, cy = h / 2;
    const colors = ['#818cf8', '#a855f7', '#38bdf8', '#c4b5fd'];
    const parts = Array.from({ length: 58 }, () => {
      const ang = Math.random() * Math.PI * 2;
      const spd = 0.25 + Math.random() * 1.15;
      const dist = 20 + Math.random() * 140;
      return {
        x: cx + Math.cos(ang) * dist,
        y: cy + Math.sin(ang) * dist,
        vx: Math.cos(ang) * spd,
        vy: Math.sin(ang) * spd - 0.12,
        r: 1.1 + Math.random() * 2.2,
        a: 0.2 + Math.random() * 0.6,
        c: colors[Math.floor(Math.random() * colors.length)]
      };
    });
    const tick = () => {
      ctx.clearRect(0, 0, w, h);
      for (const p of parts) {
        p.x += p.vx;
        p.y += p.vy;
        p.a *= 0.994;
        ctx.globalAlpha = p.a;
        ctx.fillStyle = p.c;
        ctx.beginPath();
        ctx.arc(p.x, p.y, p.r, 0, Math.PI * 2);
        ctx.fill();
      }
      ctx.globalAlpha = 1;
      bootRaf = requestAnimationFrame(tick);
    };
    if (bootRaf) cancelAnimationFrame(bootRaf);
    bootRaf = requestAnimationFrame(tick);
  }

  if (bootSafetyTimer) clearTimeout(bootSafetyTimer);
  bootSafetyTimer = setTimeout(closeBootSplash, 4200);
}

document.getElementById('boot-skip').addEventListener('click', closeBootSplash);

// ─── FIRST-RUN ONBOARDING WIZARD ──────────────────────────────────────────────
function setOnboardStep(step) {
  document.querySelectorAll('.onb-step').forEach(s => s.classList.remove('active'));
  document.querySelectorAll('.onboard-dot').forEach(d => d.classList.toggle('active', parseInt(d.dataset.step, 10) === step));
  document.getElementById(`onb-step-${step}`)?.classList.add('active');
  setGpFocus(getFocusableElements(`#onb-step-${step}`)[0]);
}

function openOnboardingWizard() {
  document.querySelectorAll('#onb-step-1 .onb-choice').forEach(b =>
    b.classList.toggle('active', b.dataset.theme === (state.settings.themePreset || 'ps5')));
  document.querySelectorAll('#onb-step-2 .onb-choice').forEach(b =>
    b.classList.toggle('active', parseFloat(b.dataset.scale) === (state.settings.uiScale || 1)));
  document.getElementById('modal-onboarding').classList.remove('hidden');
  setOnboardStep(1);
}

function finishOnboarding() {
  sound.playConfirm();
  document.getElementById('modal-onboarding').classList.add('hidden');
  clearGpFocus();
  state.settings.onboardingCompleted = true;
  send('saveSettings', state.settings);
}

document.querySelectorAll('#onb-step-1 .onb-choice').forEach(btn => {
  btn.addEventListener('click', () => {
    sound.playNav();
    document.querySelectorAll('#onb-step-1 .onb-choice').forEach(b => b.classList.remove('active'));
    btn.classList.add('active');
    state.settings.themePreset = btn.dataset.theme;
    document.body.dataset.theme = btn.dataset.theme;
    document.getElementById('set-theme').value = btn.dataset.theme;
  });
});

document.querySelectorAll('#onb-step-2 .onb-choice').forEach(btn => {
  btn.addEventListener('click', () => {
    sound.playNav();
    document.querySelectorAll('#onb-step-2 .onb-choice').forEach(b => b.classList.remove('active'));
    btn.classList.add('active');
    const sc = parseFloat(btn.dataset.scale) || 1;
    state.settings.uiScale = sc;
    document.documentElement.style.zoom = String(sc);
    document.getElementById('set-ui-scale').value = String(sc);
  });
});

document.getElementById('onb-next-1').addEventListener('click', () => { sound.playConfirm(); setOnboardStep(2); });
document.getElementById('onb-back-2').addEventListener('click', () => { sound.playBack(); setOnboardStep(1); });
document.getElementById('onb-next-2').addEventListener('click', () => { sound.playConfirm(); setOnboardStep(3); });
document.getElementById('onb-back-3').addEventListener('click', () => { sound.playBack(); setOnboardStep(2); });
document.getElementById('onb-auto-scan').addEventListener('click', () => { finishOnboarding(); send('autoScanClients'); });
document.getElementById('onb-pick-folder').addEventListener('click', () => { finishOnboarding(); send('scanGames'); });
document.getElementById('onb-add-exe').addEventListener('click', () => { finishOnboarding(); send('addCustomGame'); });
document.getElementById('onb-finish').addEventListener('click', finishOnboarding);
document.getElementById('set-run-onboarding').addEventListener('click', () => { sound.playConfirm(); openOnboardingWizard(); });

document.getElementById('set-sound-enabled').addEventListener('change', saveCurrentSettings);
document.getElementById('set-sound-volume').addEventListener('input', (e) => {
  document.getElementById('set-volume-label').textContent = `${e.target.value}%`;
  saveCurrentSettings();
});
document.getElementById('set-fullscreen').addEventListener('change', saveCurrentSettings);
document.getElementById('set-controller-style').addEventListener('change', saveCurrentSettings);
document.getElementById('set-theme').addEventListener('change', saveCurrentSettings);
document.getElementById('set-ui-scale').addEventListener('change', saveCurrentSettings);
document.getElementById('set-video-bg').addEventListener('change', saveCurrentSettings);
document.getElementById('set-newyear').addEventListener('change', saveCurrentSettings);
document.getElementById('set-autostart').addEventListener('change', saveCurrentSettings);

// ─── NEW YEAR GARLAND & SNOW (TIME-OF-DAY AWARE) ────────────────────────────
let snowRaf = null;
let snowFlakes = [];

function isNightTime() {
  const h = new Date().getHours();
  return h >= 18 || h < 6;
}

function buildGarlandIfNeeded() {
  const el = document.getElementById('ny-garland');
  if (!el || el.dataset.built === '1') return;
  el.dataset.built = '1';
  const count = 32;
  let html = '<svg class="ny-wire" viewBox="0 0 1000 22" preserveAspectRatio="none"><path d="M0,2 Q125,18 250,4 T500,4 T750,4 T1000,2" fill="none" stroke="rgba(255,255,255,0.2)" stroke-width="1.5"/></svg>';
  for (let i = 0; i < count; i++) {
    const pct = ((i + 0.5) / count) * 100;
    const drop = 4 + Math.sin((i % 8) / 7 * Math.PI) * 9;
    const delay = (i * 0.27 % 2.4).toFixed(2);
    const dur = (2.1 + (i % 4) * 0.45).toFixed(2);
    html += `<span class="ny-bulb b${i % 3}" style="left:${pct.toFixed(2)}%;top:${drop.toFixed(1)}px;animation-delay:${delay}s;animation-duration:${dur}s;"></span>`;
  }
  el.innerHTML = html;
}

function stopSnow(hide = true) {
  if (snowRaf) { cancelAnimationFrame(snowRaf); snowRaf = null; }
  if (hide) {
    document.getElementById('snow-canvas')?.classList.add('hidden');
    snowFlakes = [];
  }
}

function startSnow() {
  const canvas = document.getElementById('snow-canvas');
  if (!canvas) return;
  canvas.classList.remove('hidden');
  const ctx = canvas.getContext('2d');
  const resize = () => {
    canvas.width = window.innerWidth;
    canvas.height = window.innerHeight;
  };
  if (canvas.width !== window.innerWidth || canvas.height !== window.innerHeight) resize();

  if (snowFlakes.length === 0) {
    snowFlakes = Array.from({ length: 68 }, () => ({
      x: Math.random() * canvas.width,
      y: Math.random() * canvas.height,
      r: 1.2 + Math.random() * 2.6,
      vy: 0.45 + Math.random() * 0.85,
      swayOffset: Math.random() * Math.PI * 2,
      a: 0.28 + Math.random() * 0.55
    }));
  }

  if (snowRaf) cancelAnimationFrame(snowRaf);
  const tick = (now) => {
    if (!state.settings.newYearMode) {
      snowRaf = null;
      return;
    }
    if (canvas.width !== window.innerWidth || canvas.height !== window.innerHeight) resize();
    const w = canvas.width, h = canvas.height;
    const night = isNightTime();
    // Day: gentle wind blowing sideways; Evening/Night: calm vertical snowfall
    const wind = night ? 0 : (Math.sin(now * 0.00032) * 0.75 + 0.35);

    ctx.clearRect(0, 0, w, h);
    for (const f of snowFlakes) {
      const sway = Math.sin(now * 0.0011 + f.swayOffset) * (night ? 0.18 : 0.35);
      f.y += f.vy * (night ? 0.82 : 1.0);
      f.x += wind + sway;
      if (f.y > h + 8) { f.y = -8; f.x = Math.random() * w; }
      if (f.x > w + 8) f.x = -8;
      if (f.x < -8) f.x = w + 8;

      ctx.globalAlpha = f.a;
      ctx.fillStyle = night ? '#fff7ed' : '#f0f9ff';
      ctx.beginPath();
      ctx.arc(f.x, f.y, f.r, 0, Math.PI * 2);
      ctx.fill();
    }
    ctx.globalAlpha = 1;
    snowRaf = requestAnimationFrame(tick);
  };
  snowRaf = requestAnimationFrame(tick);
}

function updateNewYearMode() {
  const garland = document.getElementById('ny-garland');
  if (!state.settings.newYearMode) {
    garland?.classList.add('hidden');
    stopSnow(true);
    return;
  }
  buildGarlandIfNeeded();
  if (garland) {
    garland.classList.remove('hidden', 'day', 'night');
    garland.classList.add(isNightTime() ? 'night' : 'day');
  }
  startSnow();
}

setInterval(() => {
  if (state.settings.newYearMode) {
    const garland = document.getElementById('ny-garland');
    if (garland) {
      garland.classList.remove('day', 'night');
      garland.classList.add(isNightTime() ? 'night' : 'day');
    }
  }
}, 60000);

// Power Modal
function openAddGameModal() {
  const m = document.getElementById('modal-add-game');
  if (!m) return;
  m.classList.remove('hidden');
  setGpFocus(document.getElementById('add-choice-steam'));
}

document.getElementById('add-game-close')?.addEventListener('click', closeModals);
document.getElementById('add-choice-local')?.addEventListener('click', () => {
  sound.playConfirm();
  document.getElementById('modal-add-game').classList.add('hidden');
  send('addCustomGame');
});
document.getElementById('add-choice-steam')?.addEventListener('click', () => {
  sound.playConfirm();
  document.getElementById('modal-add-game').classList.add('hidden');
  state.clientSource = 'Steam';
  document.querySelectorAll('#client-sources .chip').forEach(c => c.classList.toggle('active', c.dataset.source === 'Steam'));
  switchTab('clients');
});

document.getElementById('cdet-add-library')?.addEventListener('click', () => {
  if (!state.selectedClientGame) return;
  sound.playConfirm();
  send('addClientGameToLibrary', state.selectedClientGame);
  const btn = document.getElementById('cdet-add-library');
  if (btn) {
    btn.textContent = '✔ В библиотеке';
    btn.disabled = true;
  }
});

document.getElementById('btn-power').addEventListener('click', () => {
  sound.playConfirm();
  document.getElementById('modal-power').classList.remove('hidden');
});
document.getElementById('power-close').addEventListener('click', closeModals);
document.querySelectorAll('.power-btn').forEach(b => {
  b.addEventListener('click', () => send('systemAction', { cmd: b.dataset.cmd }));
});

// Clock
function updateClock() {
  const now = new Date();
  document.getElementById('clock').textContent = now.toLocaleTimeString('ru-RU', { hour: '2-digit', minute: '2-digit' });
}
updateClock();
setInterval(updateClock, 15000);

function safeHttpUrl(u) {
  if (!u || typeof u !== 'string') return '';
  return /^https?:\/\//i.test(u.trim()) ? u.trim() : '';
}

function escapeHtml(s) {
  return (s || '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
}

// Start
send('init');
