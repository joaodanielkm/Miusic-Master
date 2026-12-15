/* MiusicMaster – cliente da jam
 * - Conecta ao hub SignalR (/hub)
 * - Renderiza sala, fila, participantes e painel do host
 * - Controla os players do YouTube (IFrame API) e do Spotify (Embed IFrame API)
 * - O player do HOST é a fonte da verdade: ele avisa fim de faixa e sincroniza posição.
 */

const $ = (s) => document.querySelector(s);
const PERM_LABELS = {
  addTracks: '➕ Adicionar',
  removeTracks: '🗑 Remover',
  controlPlayback: '⏯ Controlar',
  skip: '⏭ Pular',
  importPlaylists: '📃 Playlist',
};
const PERM_SERVER = {
  addTracks: 'AddTracks',
  removeTracks: 'RemoveTracks',
  controlPlayback: 'ControlPlayback',
  skip: 'Skip',
  importPlaylists: 'ImportPlaylists',
};

// ---------------------------------------------------------------- estado
let conn = null;
let state = null;      // RoomState vindo do servidor
let myId = null;       // meu participantId
let myName = '';
let roomCode = '';
let audioUnlocked = false;
const chat = initChat();

const me = () => state?.participants.find((p) => p.id === myId) ?? null;
const amHost = () => me()?.isHost === true;
const can = (perm) => amHost() || me()?.permissions?.[perm] === true;

// ---------------------------------------------------------------- util
function toast(msg, isError = false) {
  const el = document.createElement('div');
  el.className = 'toast' + (isError ? ' error' : '');
  el.textContent = msg;
  $('#toasts').appendChild(el);
  setTimeout(() => el.remove(), 3500);
}

function fmtTime(s) {
  if (!isFinite(s) || s < 0) s = 0;
  const m = Math.floor(s / 60);
  const r = Math.floor(s % 60);
  return `${m}:${r.toString().padStart(2, '0')}`;
}

function providerLabel(p) {
  return p === 'spotify' ? 'Spotify' : p === 'youTubeMusic' ? 'YouTube Music' : 'YouTube';
}
function providerClass(p) {
  return p === 'spotify' ? 'spotify' : p === 'youTubeMusic' ? 'youtubeMusic' : 'youtube';
}

async function copy(text, okMsg) {
  try {
    await navigator.clipboard.writeText(text);
    toast(okMsg);
  } catch {
    prompt('Copie:', text);
  }
}

const connectionError = 'Não foi possível conectar ao MiusicMaster. Tente novamente em alguns instantes.';

function userMessage(err, fallback) {
  // Apenas as mensagens de negócio do hub são destinadas aos participantes.
  const message = err?.message?.match(/\bHubException:\s*(.+)/)?.[1];
  if (message) return message;
  if (err?.statusCode === 429) return 'Muitas tentativas. Aguarde um pouco e tente novamente.';
  return conn?.state === 'Connected' ? fallback : connectionError;
}

async function invoke(method, ...args) {
  try {
    return await conn.invoke(method, ...args);
  } catch (err) {
    toast(userMessage(err, 'Não foi possível concluir essa ação. Tente novamente.'), true);
    throw err;
  }
}

// ---------------------------------------------------------------- endereço pelo nome
// O YouTube recusa músicas de gravadora (erro 150) quando a jam é aberta por um IP
// (ex.: http://192.168.1.204:8080). Aberta pelo nome do PC, toca. Se o servidor tem um
// endereço preferido e este navegador consegue alcançá-lo, vai para lá.
const openedByIp = /^\d{1,3}(\.\d{1,3}){3}$/.test(location.hostname) || location.hostname.includes(':');
let preferredUrl = '';
let configPromise = null;
function loadConfig() {
  configPromise ??= fetch('api/config', { cache: 'no-store' })
    .then((r) => r.json())
    .catch(() => ({}));
  return configPromise;
}

async function goToPreferredAddress() {
  if (!openedByIp) return;
  try {
    const cfg = await loadConfig();
    preferredUrl = (cfg.urlPreferida || '').replace(/\/+$/, '');
    if (!preferredUrl || new URL(preferredUrl).host === location.host) return;
    const ctrl = new AbortController();
    const timer = setTimeout(() => ctrl.abort(), 2500);
    await fetch(preferredUrl + '/api/config', { mode: 'no-cors', cache: 'no-store', signal: ctrl.signal });
    clearTimeout(timer);
    location.replace(preferredUrl + location.pathname + location.search);
  } catch {
    // não deu para confirmar que este PC alcança o nome: fica no IP e oferece o link
    showIpBanner();
  }
}

function showIpBanner() {
  if (!preferredUrl || sessionStorage.getItem('jam.ipBannerClosed')) return;
  const link = $('#ip-banner-link');
  link.textContent = `Abrir por ${preferredUrl.replace(/^https?:\/\//, '')}`;
  link.onclick = (e) => {
    e.preventDefault();
    const room = roomCode ? `?room=${roomCode}` : location.search;
    location.href = preferredUrl + location.pathname + room;
  };
  $('#ip-banner-close').onclick = () => {
    sessionStorage.setItem('jam.ipBannerClosed', '1');
    $('#ip-banner').hidden = true;
  };
  $('#ip-banner').hidden = false;
}
goToPreferredAddress();

// ---------------------------------------------------------------- atualização
// Quando o servidor é atualizado, a conexão cai e volta. Se o app.js mudou,
// recarrega a página para ninguém ficar com a versão antiga aberta.
const APP_JS = document.querySelector('script[src^="app.js"]')?.getAttribute('src') || 'app.js';
let appVersion = null;
async function fetchAppVersion() {
  try {
    const r = await fetch(APP_JS, { method: 'HEAD', cache: 'no-store' });
    return r.ok ? (r.headers.get('ETag') || r.headers.get('Last-Modified')) : null;
  } catch { return null; }
}
fetchAppVersion().then((v) => { appVersion = v; });

async function reloadIfUpdated() {
  if (!appVersion) return false;
  const v = await fetchAppVersion();
  if (!v || v === appVersion) return false;
  toast('A jam foi atualizada. Recarregando…');
  setTimeout(() => location.reload(), 800);
  return true;
}

// ---------------------------------------------------------------- conexão
function initConnection() {
  conn = new signalR.HubConnectionBuilder()
    .withUrl('/hub')
    .withAutomaticReconnect()
    .configureLogging(signalR.LogLevel.Warning)
    .build();

  conn.on('StateUpdated', onState);
  conn.on('PositionSync', onPositionSync);
  conn.on('Notice', (m) => toast(m));
  conn.on('ChatMessage', chat.receive);
  conn.on('StickerAdded', chat.stickerAdded);
  conn.on('Kicked', () => leaveToLanding('Você foi removido da sala pelo host.'));

  conn.onreconnecting(() => toast('Conexão instável, reconectando…'));
  conn.onreconnected(async () => {
    if (await reloadIfUpdated()) return;
    // O servidor nos removeu da sala quando a conexão caiu: entramos de novo.
    if (!roomCode) return;
    try {
      chat.beginJoin();
      const res = await conn.invoke('JoinRoom', roomCode, myName);
      myId = res.participantId;
      chat.join(res.messages);
      onState(res.state);
      toast('Reconectado.');
    } catch (err) {
      leaveToLanding(userMessage(err, 'Não foi possível voltar à sala. Tente entrar novamente.'));
    }
  });
  conn.onclose(async () => {
    if (await reloadIfUpdated()) return;
    if (roomCode && conn.state === 'Disconnected') {
      leaveToLanding('A conexão com a sala foi perdida. Tente entrar novamente.');
    }
  });
}

// ---------------------------------------------------------------- landing
function initLanding() {
  const params = new URLSearchParams(location.search);
  const codeFromUrl = (params.get('room') || '').toUpperCase();
  $('#name').value = localStorage.getItem('jam.name') || '';
  if (codeFromUrl) $('#code').value = codeFromUrl;

  $('#btn-create').addEventListener('click', () => enter('create'));
  $('#join-form').addEventListener('submit', e => {
    e.preventDefault();
    if ($('#name').value.trim() && !$('#code').value.trim()) {
      $('#code').focus();
      return showLandingError('Informe o código ou escolha “Criar nova sala”.');
    }
    enter('join');
  });
  $('#join-form').addEventListener('input', () => showLandingError(''));
}

function showLandingError(msg) {
  const el = $('#landing-error');
  el.textContent = msg;
  el.hidden = !msg;
}

async function enter(mode) {
  if ($('#btn-create').disabled) return;
  const name = $('#name').value.trim();
  const code = $('#code').value.trim().toUpperCase();
  if (!name) {
    $('#name').focus();
    return showLandingError('Digite seu apelido para continuar.');
  }
  if (mode === 'join' && code.length !== 6) return showLandingError('O código da sala tem 6 caracteres.');
  showLandingError('');
  localStorage.setItem('jam.name', name);
  myName = name;

  $('#btn-create').disabled = $('#btn-join').disabled = true;
  try {
    if (!conn) initConnection();
    if (conn.state === 'Disconnected') await conn.start();
    if (conn.state !== 'Connected') {
      return showLandingError('Estamos restabelecendo a conexão. Tente novamente em alguns instantes.');
    }
    chat.beginJoin();
    const res = mode === 'create'
      ? await conn.invoke('CreateRoom', name)
      : await conn.invoke('JoinRoom', code, name);
    myId = res.participantId;
    roomCode = res.state.code;
    audioUnlocked = true; // o clique em Criar/Entrar já conta como gesto do usuário
    history.replaceState(null, '', `?room=${roomCode}`);
    $('#landing').hidden = true;
    $('#room').hidden = false;
    chat.join(res.messages);
    onState(res.state);
  } catch (err) {
    const action = mode === 'create' ? 'criar a sala' : 'entrar na sala';
    showLandingError(userMessage(err, `Não foi possível ${action}. Tente novamente.`));
  } finally {
    $('#btn-create').disabled = $('#btn-join').disabled = false;
  }
}

function leaveToLanding(msg) {
  $('#rename-dialog').close();
  chat.clear();
  roomCode = '';
  myId = null;
  state = null;
  player.unload();
  $('#room').hidden = true;
  $('#landing').hidden = false;
  history.replaceState(null, '', location.pathname);
  $('#code').value = '';
  if (msg) showLandingError(msg);
}

// ---------------------------------------------------------------- sala: eventos de UI
function initRoom() {
  const rename = $('#rename-dialog'), nickname = $('#new-name');
  const save = $('#rename-save'), cancel = $('#rename-cancel'), error = $('#rename-error');
  $('#btn-rename').onclick = () => {
    nickname.value = myName;
    error.hidden = true;
    rename.showModal();
    nickname.select();
  };
  cancel.onclick = () => rename.close();
  rename.oncancel = e => { if (save.disabled) e.preventDefault(); };
  $('#rename-form').onsubmit = async e => {
    e.preventDefault();
    if (save.disabled) return;
    const name = nickname.value.trim();
    if (!name) {
      error.textContent = 'Digite um apelido.';
      error.hidden = false;
      nickname.focus();
      return;
    }
    if (name === myName) return rename.close();
    save.disabled = cancel.disabled = nickname.disabled = true;
    try {
      await conn.invoke('Rename', name);
      rename.close();
    } catch (err) {
      error.textContent = userMessage(err, 'Não foi possível mudar o apelido. Tente novamente.');
      error.hidden = false;
    } finally {
      save.disabled = cancel.disabled = nickname.disabled = false;
    }
  };
  $('#btn-copy-link').addEventListener('click', () =>
    copy(`${location.origin}${location.pathname}?room=${roomCode}`, 'Link copiado! Mande para a galera.'));
  $('#btn-copy-code').addEventListener('click', () => copy(roomCode, 'Código copiado!'));
  $('#btn-leave').addEventListener('click', async () => {
    try { await conn.invoke('LeaveRoom'); } catch { /* ignora */ }
    leaveToLanding('');
  });

  $('#add-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const text = $('#add-url').value.trim();
    if (!text) return;
    $('#btn-add').disabled = true;
    try {
      if (!looksLikeLink(text)) {
        await searchYouTube(text);
        return;
      }
      const playlist = playlistInfo(text);
      if (playlist && !can('importPlaylists')) {
        if (!playlist.hasVideo) {
          toast('O host bloqueou a importação de playlists. Adicione as músicas uma por uma.', true);
          return;
        }
        await invoke('AddTrack', text);
        toast('O host bloqueou playlists: entrou só esta música.');
      } else if (playlist && (!playlist.hasVideo || confirm('Esse link é de uma playlist. Importar a playlist inteira?\n\nOK = playlist inteira · Cancelar = só esta música'))) {
        const r = await invoke('ImportPlaylist', text);
        toast(r.stoppedBecause
          ? `${r.added} de ${r.total} músicas entraram na fila (${r.stoppedBecause}).`
          : `${r.added} músicas da playlist entraram na fila.`);
      } else {
        await invoke('AddTrack', text);
      }
      $('#add-url').value = '';
      closeSearch();
    } catch { /* toast já exibido */ } finally {
      $('#btn-add').disabled = !can('addTracks');
    }
  });
  $('#btn-search-close').addEventListener('click', closeSearch);

  $('#btn-playpause').addEventListener('click', () => {
    if (!state?.current) return;
    invoke(state.isPlaying ? 'Pause' : 'Play').catch(() => {});
  });
  $('#btn-skip').addEventListener('click', () => invoke('Skip').catch(() => {}));

  const seek = $('#seek');
  let seeking = false;
  seek.addEventListener('pointerdown', () => (seeking = true));
  seek.addEventListener('input', () => {
    if (!seeking) return;
    $('#time-cur').textContent = fmtTime((seek.value / 1000) * player.duration());
  });
  seek.addEventListener('change', () => {
    seeking = false;
    const dur = player.duration();
    if (dur > 0) invoke('Seek', (seek.value / 1000) * dur).catch(() => {});
  });
  player.isSeeking = () => seeking;

  $('#btn-audio-gate').addEventListener('click', () => {
    audioUnlocked = true;
    $('#audio-gate').hidden = true;
    if (state) player.apply(state);
  });
}

// ---------------------------------------------------------------- busca e playlist do YouTube
let searchEnabled = false;
loadConfig().then((cfg) => {
  searchEnabled = cfg.buscaYouTube === true;
  if (searchEnabled) $('#add-url').placeholder = 'Digite o nome da música ou cole um link (YouTube, YouTube Music, Spotify)';
});

function looksLikeLink(text) {
  return /^(https?:\/\/|spotify:)/i.test(text) || /^(www\.|m\.|music\.)?(youtube\.com|youtu\.be|open\.spotify\.com)\//i.test(text);
}

function playlistInfo(text) {
  try {
    const u = new URL(/^https?:\/\//i.test(text) ? text : 'https://' + text);
    if (!/(^|\.)youtube\.com$|^youtu\.be$/i.test(u.hostname)) return null;
    const list = u.searchParams.get('list');
    if (!list) return null;
    const hasVideo = u.searchParams.has('v') || u.hostname === 'youtu.be';
    return { list, hasVideo };
  } catch { return null; }
}

function fmtDuration(s) {
  if (s == null) return '';
  const h = Math.floor(s / 3600);
  return h > 0 ? `${h}:${fmtTime(s % 3600).padStart(5, '0')}` : fmtTime(s);
}

function closeSearch() {
  $('#search-box').hidden = true;
  $('#search-results').innerHTML = '';
}

async function searchYouTube(query) {
  if (!searchEnabled) {
    toast('Cole um link do YouTube, YouTube Music ou Spotify.', true);
    return;
  }
  $('#search-box').hidden = false;
  $('#search-label').textContent = `Buscando "${query}"…`;
  $('#search-results').innerHTML = '';
  let results;
  try {
    results = await invoke('SearchYouTube', query);
  } catch {
    closeSearch();
    return;
  }
  $('#search-label').textContent = results.length
    ? `Resultados para "${query}"`
    : `Nada encontrado para "${query}".`;
  const ul = $('#search-results');
  for (const r of results) {
    const li = document.createElement('li');
    li.className = 'track search-results-item';
    const thumb = r.thumbnail
      ? `<img class="thumb" src="${escapeHtml(r.thumbnail)}" alt="" loading="lazy">`
      : `<div class="thumb">▶️</div>`;
    li.innerHTML = `
      ${thumb}
      <div class="info">
        <div class="title" title="${escapeHtml(r.title)}">${escapeHtml(r.title)}</div>
        <div class="sub">${escapeHtml(r.channel)}${r.durationSeconds != null ? ' · ' + fmtDuration(r.durationSeconds) : ''}</div>
      </div>
      <div class="actions"><button class="btn tiny" title="Adicionar à fila">➕</button></div>`;
    const btn = li.querySelector('button');
    btn.addEventListener('click', async () => {
      btn.disabled = true;
      try {
        await invoke('AddTrack', `https://www.youtube.com/watch?v=${r.videoId}`);
        btn.textContent = '✓';
        btn.title = 'Adicionada';
      } catch {
        btn.disabled = false;
      }
    });
    ul.appendChild(li);
  }
}

// ---------------------------------------------------------------- render
function onState(s) {
  state = s;
  if (!me()) return; // estado antigo ou fomos removidos
  if (myName !== me().name) {
    myName = me().name;
    $('#name').value = myName;
    localStorage.setItem('jam.name', myName);
  }
  render();
  player.apply(s);
}

function onPositionSync(seconds, playing) {
  if (!state || amHost()) return;
  state.position = seconds;
  state.isPlaying = playing;
  state._syncedAt = Date.now();
  player.correctDrift(seconds, playing);
}

function render() {
  const s = state;
  $('#room-code').textContent = s.code;

  // tocando agora
  const cur = s.current;
  $('#np-title').textContent = cur ? cur.title : 'Nada tocando';
  $('#np-sub').textContent = cur
    ? `${cur.author ? cur.author + ' · ' : ''}adicionado por ${cur.addedByName}`
    : 'Adicione um link para começar';
  const badge = $('#np-provider');
  badge.hidden = !cur;
  if (cur) {
    badge.textContent = providerLabel(cur.provider);
    badge.className = 'badge ' + providerClass(cur.provider);
  }

  // controles
  const ctrl = can('controlPlayback');
  $('#btn-playpause').disabled = !ctrl || !cur;
  $('#btn-playpause').textContent = s.isPlaying ? '⏸' : '▶';
  $('#seek').disabled = !ctrl || !cur;
  $('#btn-skip').disabled = !can('skip') || !cur;
  $('#controls-hint').hidden = ctrl;

  // adicionar
  const add = can('addTracks');
  $('#add-url').disabled = !add;
  $('#btn-add').disabled = !add;
  $('#add-hint').hidden = add;

  renderQueue();
  renderHistory();
  renderPeople();
  renderHostPanel();
}

function trackItem(t, idx, actionsHtml) {
  const li = document.createElement('li');
  li.className = 'track';
  const thumb = t.thumbnail
    ? `<img class="thumb" src="${escapeHtml(t.thumbnail)}" alt="" loading="lazy">`
    : `<div class="thumb">${t.provider === 'spotify' ? '🟢' : '▶️'}</div>`;
  li.innerHTML = `
    <div class="idx">${idx}</div>
    ${thumb}
    <div class="info">
      <div class="title" title="${escapeHtml(t.title)}">${escapeHtml(t.title)}</div>
      <div class="sub">${providerLabel(t.provider)}${t.author ? ' · ' + escapeHtml(t.author) : ''} · por ${escapeHtml(t.addedByName)}</div>
    </div>
    <div class="actions">${actionsHtml}</div>`;
  return li;
}

function renderQueue() {
  const ul = $('#queue');
  ul.innerHTML = '';
  const q = state.queue;
  $('#queue-count').textContent = q.length;
  $('#queue-empty').hidden = q.length > 0;

  q.forEach((t, i) => {
    const mine = t.addedById === myId;
    const canRemove = mine || can('removeTracks');
    const canReorder = can('removeTracks');
    const actions = [
      can('skip') ? `<button class="btn tiny" data-act="play" title="Tocar agora">▶</button>` : '',
      canReorder && i > 0 ? `<button class="btn tiny" data-act="up" title="Subir">↑</button>` : '',
      canReorder && i < q.length - 1 ? `<button class="btn tiny" data-act="down" title="Descer">↓</button>` : '',
      canRemove ? `<button class="btn tiny" data-act="remove" title="Remover">✕</button>` : '',
    ].join('');
    const li = trackItem(t, i + 1, actions);
    li.addEventListener('click', (e) => {
      const act = e.target.closest('[data-act]')?.dataset.act;
      if (!act) return;
      if (act === 'play') invoke('PlayTrack', t.id).catch(() => {});
      if (act === 'remove' && confirm(`Remover “${t.title}” da fila?`))
        invoke('RemoveTrack', t.id).catch(() => {});
      if (act === 'up') invoke('MoveTrack', t.id, i - 1).catch(() => {});
      if (act === 'down') invoke('MoveTrack', t.id, i + 1).catch(() => {});
    });
    ul.appendChild(li);
  });
}

function renderHistory() {
  const h = state.history || [];
  $('#history-card').hidden = h.length === 0;
  const ul = $('#history');
  ul.innerHTML = '';
  [...h].reverse().forEach((t, i) => {
    const actions = can('addTracks') ? `<button class="btn tiny" data-act="readd" title="Adicionar de novo">↻</button>` : '';
    const li = trackItem(t, i + 1, actions);
    li.addEventListener('click', (e) => {
      if (e.target.closest('[data-act]')?.dataset.act === 'readd') invoke('AddTrack', t.url).catch(() => {});
    });
    ul.appendChild(li);
  });
}

function permToggle(key, checked, disabled, onChange) {
  const label = document.createElement('label');
  label.className = 'toggle';
  label.innerHTML = `<input type="checkbox" ${checked ? 'checked' : ''} ${disabled ? 'disabled' : ''}><span>${PERM_LABELS[key]}</span>`;
  label.querySelector('input').addEventListener('change', (e) => onChange(e.target.checked));
  return label;
}

function renderPeople() {
  const ul = $('#people');
  ul.innerHTML = '';
  const people = [...state.participants].sort((a, b) => (b.isHost - a.isHost) || (new Date(a.joinedAt) - new Date(b.joinedAt)));
  $('#people-count').textContent = people.length;
  const host = amHost();

  for (const p of people) {
    const li = document.createElement('li');
    li.className = 'person';
    const row = document.createElement('div');
    row.className = 'person-row';
    row.innerHTML = `
      <div class="name">${p.isHost ? '👑' : '🎵'} <span>${escapeHtml(p.name)}</span> ${p.id === myId ? '<em class="me">(você)</em>' : ''}</div>`;
    li.appendChild(row);

    if (host && !p.isHost) {
      // host vê interruptores para cada pessoa
      const grid = document.createElement('div');
      grid.className = 'perm-grid';
      for (const key of Object.keys(PERM_LABELS)) {
        grid.appendChild(permToggle(key, p.permissions[key], false, (v) =>
          invoke('SetPermission', p.id, PERM_SERVER[key], v).catch(() => {})));
      }
      li.appendChild(grid);

      const actions = document.createElement('div');
      actions.className = 'host-actions';
      actions.innerHTML = `
        <button class="btn tiny" data-act="host">👑 Tornar host</button>
        <button class="btn tiny danger-outline" data-act="kick">Expulsar</button>`;
      actions.addEventListener('click', (e) => {
        const act = e.target.closest('[data-act]')?.dataset.act;
        if (act === 'host' && confirm(`Transferir o host para ${p.name}? Você perderá o controle da sala.`))
          invoke('TransferHost', p.id).catch(() => {});
        if (act === 'kick' && confirm(`Remover ${p.name} da sala?`))
          invoke('Kick', p.id).catch(() => {});
      });
      li.appendChild(actions);
    } else {
      const chips = document.createElement('div');
      chips.className = 'chips';
      if (p.isHost) chips.innerHTML = `<span class="chip host">Host · todas as permissões</span>`;
      else chips.innerHTML = Object.keys(PERM_LABELS)
        .map((k) => `<span class="chip ${p.permissions[k] ? 'on' : ''}">${PERM_LABELS[k]}</span>`)
        .join('');
      li.appendChild(chips);
    }
    ul.appendChild(li);
  }
}

function renderHostPanel() {
  const panel = $('#host-panel');
  panel.hidden = !amHost();
  if (panel.hidden) return;
  const grid = $('#default-perms');
  grid.innerHTML = '';
  for (const key of Object.keys(PERM_LABELS)) {
    grid.appendChild(permToggle(key, state.defaultPermissions[key], false, (v) =>
      invoke('SetDefaultPermission', PERM_SERVER[key], v).catch(() => {})));
  }
}

function escapeHtml(s) {
  return String(s ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
}

// ---------------------------------------------------------------- player
const player = {
  kind: null,            // 'yt' | 'sp' | null
  loadedTrackId: null,
  endedFired: false,
  suppressUntil: 0,      // ignora eventos do player enquanto aplicamos comandos
  desired: { playing: false, position: 0, at: Date.now() },
  isSeeking: () => false,

  // YouTube
  yt: null, ytReady: false, ytApiReady: false, ytPending: null,
  // Spotify
  sp: null, spReady: false, spApi: null, spPending: null, spState: { position: 0, duration: 0, paused: true },

  desiredPosition() {
    const d = this.desired;
    return d.playing ? d.position + (Date.now() - d.at) / 1000 : d.position;
  },

  setDesired(playing, position) {
    this.desired = { playing, position, at: Date.now() };
  },

  suppress(ms = 1500) { this.suppressUntil = Date.now() + ms; },

  /** Só o host avisa o servidor que a faixa acabou (uma vez por faixa). */
  fireEnded() {
    if (!amHost() || this.endedFired || !this.loadedTrackId) return;
    this.endedFired = true;
    invoke('TrackEnded', this.loadedTrackId).catch(() => {});
  },
  suppressed() { return Date.now() < this.suppressUntil; },

  // ---- ciclo principal: chamado a cada StateUpdated
  apply(s) {
    const t = s.current;
    if (!t) { this.unload(); return; }

    if (!audioUnlocked) { $('#audio-gate').hidden = false; return; }

    this.setDesired(s.isPlaying, s.position);
    if (t.id !== this.loadedTrackId) {
      this.loadedTrackId = t.id;
      this.endedFired = false;
      this.load(t, s.position, s.isPlaying);
    } else {
      this.applyPlayback(s.isPlaying, s.position, true);
    }
  },

  unload() {
    this.loadedTrackId = null;
    this.kind = null;
    volume.render();
    $('#yt-wrap').hidden = true;
    $('#sp-wrap').hidden = true;
    $('#player-empty').hidden = false;
    $('#audio-gate').hidden = true;
    try { this.yt?.stopVideo(); } catch { /* ignora */ }
    try { this.sp?.pause(); } catch { /* ignora */ }
    updateProgress(0, 0);
  },

  load(track, position, playing) {
    $('#player-empty').hidden = true;
    const isSpotify = track.provider === 'spotify';
    $('#yt-wrap').hidden = isSpotify;
    $('#sp-wrap').hidden = !isSpotify;
    this.kind = isSpotify ? 'sp' : 'yt';
    volume.render();
    this.suppress(2500);
    if (isSpotify) {
      try { this.yt?.stopVideo(); } catch { /* ignora */ }
      this.loadSpotify(track, position, playing);
    } else {
      try { this.sp?.pause(); } catch { /* ignora */ }
      this.loadYouTube(track, position, playing);
    }
  },

  applyPlayback(playing, position, allowSeek) {
    this.suppress();
    if (this.kind === 'yt' && this.ytReady) {
      const cur = this.yt.getCurrentTime?.() ?? 0;
      if (allowSeek && Math.abs(cur - position) > 2.5) this.yt.seekTo(position, true);
      if (playing) this.yt.playVideo(); else this.yt.pauseVideo();
    } else if (this.kind === 'sp' && this.spReady) {
      const cur = this.spState.position / 1000;
      if (allowSeek && Math.abs(cur - position) > 2.5) this.sp.seek(position);
      if (playing) { if (this.spState.paused) this.sp.resume(); }
      else if (!this.spState.paused) this.sp.pause();
    }
  },

  correctDrift(position, playing) {
    this.setDesired(playing, position);
    const cur = this.currentTime();
    const playingLocal = this.isPlayingLocal();
    if (Math.abs(cur - position) > 2.5 || playingLocal !== playing) this.applyPlayback(playing, position, true);
  },

  currentTime() {
    if (this.kind === 'yt' && this.ytReady) return this.yt.getCurrentTime?.() ?? 0;
    if (this.kind === 'sp') return this.spState.position / 1000;
    return 0;
  },
  duration() {
    if (this.kind === 'yt' && this.ytReady) return this.yt.getDuration?.() ?? 0;
    if (this.kind === 'sp') return this.spState.duration / 1000;
    return 0;
  },
  isPlayingLocal() {
    if (this.kind === 'yt' && this.ytReady) return this.yt.getPlayerState?.() === YT.PlayerState.PLAYING;
    if (this.kind === 'sp') return !this.spState.paused;
    return false;
  },

  // ---- YouTube
  loadYouTube(track, position, playing) {
    const start = Math.max(0, Math.floor(position));
    if (!this.ytApiReady) {
      this.ytPending = { track, position, playing };
      return;
    }
    if (!this.yt) {
      this.yt = new YT.Player('yt-player', {
        videoId: track.externalId,
        playerVars: { autoplay: playing ? 1 : 0, start, controls: 0, rel: 0, playsinline: 1, modestbranding: 1, disablekb: 1, origin: location.origin },
        events: {
          onReady: () => {
            this.ytReady = true;
            volume.apply();
            this.suppress(2500);
            if (playing) this.yt.playVideo();
          },
          onStateChange: (e) => this.onYtState(e.data),
          onError: (e) => {
            const blocked = e.data === 101 || e.data === 150;
            toast(blocked && openedByIp
              ? `O YouTube bloqueia esta música quando a jam é aberta pelo IP. Abra por ${preferredUrl || 'o nome do PC servidor'}.`
              : 'O YouTube não permitiu tocar este vídeo aqui (bloqueio de incorporação).', true);
            if (amHost()) invoke('TrackEnded', this.loadedTrackId).catch(() => {});
          },
        },
      });
      return;
    }
    this.yt.loadVideoById({ videoId: track.externalId, startSeconds: start });
    volume.apply();
    if (!playing) setTimeout(() => this.yt.pauseVideo(), 600);
  },

  onYtState(st) {
    const S = YT.PlayerState;
    if (st === S.ENDED) { this.fireEnded(); return; }
    if (this.suppressed()) {
      // estamos aplicando um comando; só garantimos o estado desejado
      if (st === S.PLAYING && !this.desired.playing) this.yt.pauseVideo();
      return;
    }
    // Alguém mexeu diretamente no player (clique no vídeo) — reconcilia com o servidor
    if (st === S.PLAYING && !this.desired.playing) {
      if (can('controlPlayback')) invoke('Play').catch(() => {}); else { this.suppress(); this.yt.pauseVideo(); }
    } else if (st === S.PAUSED && this.desired.playing) {
      if (can('controlPlayback')) invoke('Pause').catch(() => {}); else { this.suppress(); this.yt.playVideo(); }
    }
  },

  // ---- Spotify
  loadSpotify(track, position, playing) {
    const uri = 'spotify:' + track.externalId.replace('/', ':');
    if (!this.spApi) {
      this.spPending = { track, position, playing };
      return;
    }
    if (!this.sp) {
      this.spApi.createController($('#sp-player'), { uri, width: '100%', height: 152 }, (ctrl) => {
        this.sp = ctrl;
        ctrl.addListener('ready', () => {
          this.spReady = true;
          this.suppress(2500);
          if (position > 1) ctrl.seek(position);
          if (playing) ctrl.play();
        });
        ctrl.addListener('playback_update', (e) => this.onSpUpdate(e.data));
      });
      return;
    }
    this.spState = { position: 0, duration: 0, paused: true };
    this.sp.loadUri(uri);
    this.suppress(2500);
    setTimeout(() => {
      if (position > 1) this.sp.seek(position);
      if (playing) this.sp.play();
    }, 400);
  },

  onSpUpdate(d) {
    this.spState = { position: d.position, duration: d.duration, paused: d.isPaused };
    if (this.kind !== 'sp') return;

    // fim de faixa: chegou ao final (o embed nem sempre marca isPaused ao terminar)
    if (d.duration > 0 && d.position >= d.duration - 500) {
      this.fireEnded();
      return;
    }
    if (this.suppressed() || d.isBuffering) return;

    const playingLocal = !d.isPaused;
    if (playingLocal && !this.desired.playing) {
      if (can('controlPlayback')) invoke('Play').catch(() => {}); else { this.suppress(); this.sp.pause(); }
    } else if (!playingLocal && this.desired.playing && d.position > 0) {
      if (can('controlPlayback')) invoke('Pause').catch(() => {}); else { this.suppress(); this.sp.resume(); }
    } else if (playingLocal && this.desired.playing) {
      const drift = d.position / 1000 - this.desiredPosition();
      if (Math.abs(drift) > 4) {
        if (can('controlPlayback')) invoke('Seek', d.position / 1000).catch(() => {});
        else { this.suppress(); this.sp.seek(this.desiredPosition()); }
      }
    }
  },
};

// ---------------------------------------------------------------- volume individual
// Cada pessoa ajusta o volume do próprio player; nada vai para o servidor
// e o volume do PC não muda. Fica salvo neste navegador.
const volume = {
  level: (() => {
    const v = parseInt(localStorage.getItem('jam.volume') ?? '', 10);
    return Number.isFinite(v) ? Math.min(100, Math.max(0, v)) : 80;
  })(),
  muted: localStorage.getItem('jam.muted') === '1',

  init() {
    const slider = $('#volume');
    slider.value = this.level;
    slider.addEventListener('input', () => {
      this.muted = slider.valueAsNumber === 0;
      if (!this.muted) this.level = slider.valueAsNumber;
      this.save();
    });
    $('#btn-mute').addEventListener('click', () => {
      this.muted = this.effective() > 0;
      if (!this.muted && this.level === 0) this.level = 50;
      this.save();
    });
    this.render();
  },

  save() {
    localStorage.setItem('jam.volume', String(this.level));
    localStorage.setItem('jam.muted', this.muted ? '1' : '0');
    this.apply();
  },

  effective() { return this.muted ? 0 : this.level; },

  /** Aplica no player do YouTube (o embed do Spotify não tem API de volume). */
  apply() {
    this.render();
    const yt = player.yt;
    if (!player.ytReady || !yt?.setVolume) return;
    try {
      yt.setVolume(this.level);
      if (this.muted || this.level === 0) yt.mute(); else yt.unMute();
    } catch { /* player ainda carregando */ }
  },

  render() {
    const v = this.effective();
    if ($('#volume').valueAsNumber !== v) $('#volume').value = v;
    $('#volume').setAttribute('aria-valuetext', `${v}%`);
    $('#volume-val').textContent = `${v}%`;
    $('#volume-waves').setAttribute('d', v === 0 ? 'M16 9l6 6m0-6-6 6' :
      v < 50 ? 'M16 9q3 3 0 6' : 'M16 9q3 3 0 6 M19 6q6 6 0 12');
    const label = v === 0 ? 'Ativar som' : 'Silenciar';
    $('#btn-mute').title = label;
    $('#btn-mute').setAttribute('aria-label', label);
    const spotify = player.kind === 'sp';
    $('#volume-controls').hidden = spotify;
    $('#volume-hint').hidden = !spotify;
  },
};

// APIs externas
window.onYouTubeIframeAPIReady = () => {
  player.ytApiReady = true;
  if (player.ytPending) {
    const p = player.ytPending; player.ytPending = null;
    player.loadYouTube(p.track, p.position, p.playing);
  }
};
window.onSpotifyIframeApiReady = (api) => {
  player.spApi = api;
  if (player.spPending) {
    const p = player.spPending; player.spPending = null;
    player.loadSpotify(p.track, p.position, p.playing);
  }
};
function loadScript(src) {
  const s = document.createElement('script');
  s.src = src; s.async = true;
  document.head.appendChild(s);
}
loadScript('https://www.youtube.com/iframe_api');
loadScript('https://open.spotify.com/embed/iframe-api/v1');

// ---------------------------------------------------------------- progresso + sync do host
function updateProgress(cur, dur) {
  if (!player.isSeeking()) {
    $('#seek').value = dur > 0 ? Math.round((cur / dur) * 1000) : 0;
    $('#time-cur').textContent = fmtTime(cur);
  }
  $('#time-dur').textContent = fmtTime(dur);
}

setInterval(() => {
  if (!state?.current || !player.kind) return;
  const cur = player.currentTime();
  const dur = player.duration();
  updateProgress(cur, dur);
  // rede de segurança: se o player parou no fim e o evento não veio, avança mesmo assim
  if (dur > 0 && cur >= dur - 0.3) player.fireEnded();
}, 500);

// Host manda a posição real a cada 4s; os outros seguem.
setInterval(() => {
  if (!state?.current || !amHost() || !player.kind || conn?.state !== 'Connected') return;
  if (player.kind === 'yt' && !player.ytReady) return;
  if (player.kind === 'sp' && !player.spReady) return;
  const playing = player.isPlayingLocal();
  const pos = player.currentTime();
  if (!playing && pos <= 0) return; // ainda carregando
  conn.invoke('SyncPosition', pos, playing).catch(() => {});
}, 4000);

// Se o host ficou parado com a faixa "tocando" no servidor mas o player local travou em pausa
// (autoplay bloqueado), avisa.
let warnedAutoplay = false;
setInterval(() => {
  if (!state?.current || !state.isPlaying || !player.kind || warnedAutoplay) return;
  if (!player.isPlayingLocal() && !player.suppressed() && player.currentTime() < 1) {
    warnedAutoplay = true;
    toast('Se o som não começou, clique no player para liberar o áudio.');
  }
}, 6000);

// ---------------------------------------------------------------- boot
initLanding();
initRoom();
volume.init();
