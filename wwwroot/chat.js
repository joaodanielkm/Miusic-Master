function initChat() {
  const log = $('#chat-log'), more = $('#chat-new');
  const form = $('#chat-form'), input = $('#chat-text');
  const toggle = $('#gif-toggle'), picker = $('#gif-picker'), preview = $('#gif-preview');
  const search = $('#gif-search'), grid = $('#gif-grid'), status = $('#gif-status');
  const reactions = [
    ['bis', 'Bis, de novo'], ['amei', 'Amei, amor'], ['hit', 'Hit, sucesso'],
    ['dj', 'DJ, aumenta'], ['kkk', 'KKK, risada'], ['danca', 'Dança, festa']
  ];
  let key = '', timer, request, selected = null;
  let stickers = [], stickerMode = false, shortcut = '';
  const stickerToggle = $('#sticker-toggle');
  const closeCreator = initStickerCreator(sticker => {
    stickerAdded(sticker);
    selectMedia(sticker.url, ':' + sticker.name + ':');
  });

  function stickerAdded(sticker) {
    if (stickers.some(item => item.name === sticker.name)) return;
    stickers.unshift(sticker);
    if (stickerMode && !picker.hidden) refresh();
  }
  let pending = [];
  let joining = false;

  function bottom() {
    log.scrollTop = log.scrollHeight;
    more.hidden = true;
  }

  more.onclick = bottom;
  const nearBottom = () => log.scrollHeight - log.scrollTop - log.clientHeight < 35;
  log.onscroll = () => { if (nearBottom()) more.hidden = true; };

  function append(m) {
    const mine = m.authorId === myId;
    const follow = mine || nearBottom();
    const row = document.createElement('div');
    row.dataset.id = m.id;
    row.className = mine ? 'bubble mine' : 'bubble';
    const author = document.createElement('strong');
    author.textContent = mine ? 'Você' : m.author;
    const time = document.createElement('time');
    time.textContent = new Date(m.sentAt).toLocaleTimeString('pt-BR', {hour:'2-digit', minute:'2-digit'});
    if (m.isNotice) {
      row.className = 'chat-notice';
      row.append(time);
    } else row.append(author, time);
    if (m.gif) {
      const image = new Image();
      image.alt = m.gif.startsWith('/api/stickers/') ? ':' + m.gif.split('/').pop() + ':' : 'GIF de ' + m.author;
      image.referrerPolicy = 'no-referrer';
      image.src = m.gif;
      row.append(image);
    }
    if (m.text) {
      const body = document.createElement('div');
      body.textContent = m.text;
      row.append(body);
    }
    const next = Array.from(log.children).find(el => Number(el.dataset.id) >= m.id);
    if (Number(next?.dataset.id) === m.id) return;
    log.insertBefore(row, next || null);
    if (log.childElementCount > 50) log.firstElementChild.remove();
    if (follow) bottom();
    else more.hidden = false;
  }

  function receive(code, message) {
    if (joining) {
      pending.push({code, message});
      if (pending.length > 50) pending.shift();
    }
    else if (code === roomCode) append(message);
  }

  function join(messages) {
    const sender = myId;
    fetch('/api/stickers').then(res => res.json()).then(items => {
      if (sender !== myId) return;
      const names = new Set(items.map(item => item.name));
      stickers = [...stickers.filter(item => !names.has(item.name)), ...items];
      if (stickerMode && !picker.hidden) refresh();
    }).catch(() => toast('Não foi possível carregar as figurinhas.', true));
    joining = false;
    log.replaceChildren();
    messages.forEach(append);
    pending.forEach(({code, message}) => receive(code, message));
    pending = [];
    bottom();
  }

  function selectMedia(url, title) {
    selected = url;
    const image = preview.querySelector('img');
    image.src = url;
    image.title = title;
    $('#gif-change span').textContent = url.startsWith('/api/stickers/') ? 'Trocar figurinha' : 'Trocar GIF';
    if (shortcut && input.value.endsWith(shortcut)) input.value = input.value.slice(0, -shortcut.length);
    preview.hidden = false;
    showPicker(false);
    input.focus();
  }

  function option(url, title) {
    const button = document.createElement('button');
    button.className = 'btn';
    button.title = title;
    button.setAttribute('aria-pressed', String(selected === url));
    const image = new Image();
    image.alt = title;
    image.loading = 'lazy';
    image.src = url;
    button.append(image);
    if (stickerMode) {
      const label = document.createElement('span');
      label.textContent = title;
      button.append(label);
    }
    button.onclick = () => selectMedia(url, title);
    grid.append(button);
  }

  function refresh() {
    clearTimeout(timer);
    request?.abort();
    grid.replaceChildren();
    grid.scrollTop = 0;
    status.textContent = '';
    const term = search.value.trim();
    $('#gif-credit').hidden = stickerMode || !key;
    if (stickerMode) {
      for (const sticker of stickers) {
        if (sticker.name.includes(term.toLowerCase())) option(sticker.url, ':' + sticker.name + ':');
      }
      if (!grid.children.length) status.textContent = term ? 'Nenhuma figurinha encontrada.' : 'Crie a primeira figurinha para todas as salas.';
      return;
    }
    if (!term || !key) {
      const normalize = s => s.normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase();
      for (const [name, title] of reactions) {
        if (normalize(title).includes(normalize(term))) option('/gifs/' + name + '.gif', title);
      }
      if (!grid.children.length) status.textContent = 'Nenhuma reação encontrada.';
      return;
    }
    status.textContent = 'Buscando…';
    timer = setTimeout(async () => {
      const {signal} = request = new AbortController();
      const params = new URLSearchParams({api_key:key, q:term, limit:24, rating:'pg', lang:'pt'});
      try {
        const res = await fetch('https://api.giphy.com/v1/gifs/search?' + params, {signal});
        if (!res.ok) throw new Error();
        const {data} = await res.json();
        if (signal.aborted) return;
        for (const gif of data) {
          const url = gif.images?.fixed_width?.url;
          if (url) option(url, gif.title || term);
        }
        status.textContent = grid.children.length ? '' : 'Nenhum GIF encontrado.';
      } catch {
        if (!signal.aborted) status.textContent = 'Busca indisponível. Limpe o campo para ver as reações.';
      }
    }, 350);
  }

  function showPicker(open, showStickers = false, token = '') {
    stickerMode = showStickers;
    shortcut = token;
    picker.hidden = !open;
    toggle.setAttribute('aria-expanded', String(open && !stickerMode));
    stickerToggle.setAttribute('aria-expanded', String(open && stickerMode));
    $('#tab-gifs').setAttribute('aria-pressed', String(!stickerMode));
    $('#tab-stickers').setAttribute('aria-pressed', String(stickerMode));
    $('#sticker-add').hidden = !stickerMode;
    $('#gif-change').setAttribute('aria-expanded', String(open));
    search.placeholder = stickerMode ? 'Buscar figurinha' : key ? 'Buscar no GIPHY' : 'Filtrar as 6 reações';
    search.setAttribute('aria-label', search.placeholder);
    search.value = token.slice(1);
    clearTimeout(timer);
    request?.abort();
    if (open) {
      refresh();
      if (!token) search.focus();
    } else grid.replaceChildren();
  }

  fetch('/api/chat/config').then(res => res.json()).then(config => {
    key = config.giphyKey;
    if (!key) return;
    if (stickerMode) return;
    search.placeholder = 'Buscar no GIPHY';
    if (!picker.hidden) refresh();
  }).catch(() => {});
  search.oninput = refresh;
  toggle.onclick = () => showPicker(picker.hidden || stickerMode);
  stickerToggle.onclick = () => showPicker(picker.hidden || !stickerMode, true);
  $('#tab-gifs').onclick = () => showPicker(true);
  $('#tab-stickers').onclick = () => showPicker(true, true);
  input.oninput = () => {
    const complete = input.value.match(/(?:^|\s):([a-z0-9_-]{1,32}):$/i);
    const exact = complete && stickers.find(item => item.name === complete[1].toLowerCase());
    if (exact) {
      shortcut = ':' + complete[1] + ':';
      selectMedia(exact.url, ':' + exact.name + ':');
      return;
    }
    const token = input.value.match(/(?:^|\s)(:[a-z0-9_-]{0,32})$/i)?.[1];
    if (token) showPicker(true, true, token);
    else if (shortcut) showPicker(false);
  };
  input.onkeydown = e => {
    if (e.key === 'Escape') showPicker(false);
    if (e.key === 'Enter' && shortcut && grid.firstElementChild) {
      e.preventDefault();
      grid.firstElementChild.click();
    }
  };
  picker.onkeydown = e => {
    if (e.key === 'Escape') { showPicker(false); toggle.focus(); }
  };

  function resetDraft() {
    selected = null;
    preview.hidden = true;
    preview.querySelector('img').removeAttribute('src');
    showPicker(false);
  }
  $('#gif-change').onclick = () => showPicker(true, selected.startsWith('/api/stickers/'));
  $('#gif-remove').onclick = resetDraft;
  form.onsubmit = async e => {
    e.preventDefault();
    if (!input.value.trim() && !selected) return;
    const sender = myId;
    const draft = input.value, gif = selected;
    try {
      await invoke('SendMessage', draft, gif);
      if (myId !== sender) return;
      if (input.value === draft) input.value = '';
      if (selected === gif) resetDraft();
      input.focus();
    } catch { /* invoke já exibiu o erro */ }
  };

  function clear() {
    closeCreator();
    stickers = [];
    joining = false;
    pending = [];
    log.replaceChildren();
    input.value = '';
    resetDraft();
  }
  return {beginJoin() { joining = true; pending = []; }, join, receive, clear, stickerAdded};
}
