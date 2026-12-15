function initStickerCreator(onSaved) {
  const dialog = $('#sticker-dialog'), form = $('#sticker-form');
  const file = $('#sticker-file'), sample = $('#sticker-sample');
  const name = $('#sticker-name'), square = $('#sticker-square');
  const save = $('#sticker-save'), error = $('#sticker-error');
  let objectUrl;

  function clearImage() {
    if (objectUrl) URL.revokeObjectURL(objectUrl);
    objectUrl = null;
    sample.hidden = true;
    sample.removeAttribute('src');
  }

  $('#sticker-add').onclick = () => dialog.showModal();
  $('#sticker-cancel').onclick = () => dialog.close();
  dialog.oncancel = e => { if (save.disabled) e.preventDefault(); };
  dialog.onclose = () => {
    form.reset();
    clearImage();
    error.textContent = '';
    sample.classList.remove('square');
  };
  square.onchange = () => {
    sample.classList.toggle('square', square.checked);
    error.textContent = '';
  };
  const slug = value => value.normalize('NFD').replace(/[\u0300-\u036f]/g, '')
    .toLowerCase().trim().replace(/\s+/g, '_').replace(/[^a-z0-9_-]/g, '').slice(0, 32);

  file.onchange = () => {
    clearImage();
    error.textContent = '';
    const image = file.files[0];
    if (!image) return;
    if (!['image/jpeg','image/png','image/webp','image/gif'].includes(image.type)) {
      file.value = '';
      error.textContent = 'Escolha um PNG, JPG, WebP ou GIF.';
      return;
    }
    objectUrl = URL.createObjectURL(image);
    sample.src = objectUrl;
    sample.hidden = false;
    if (!name.value) name.value = slug(image.name.replace(/\.[^.]+$/, ''));
  };

  form.onsubmit = async e => {
    e.preventDefault();
    if (save.disabled) return;
    name.value = slug(name.value);
    if (!name.value) {
      error.textContent = 'Informe um nome com letras ou números.';
      name.focus();
      return;
    }
    error.textContent = '';
    const controls = [file, name, square, save, $('#sticker-cancel')];
    controls.forEach(control => control.disabled = true);
    save.textContent = 'Preparando…';
    const sender = myId;
    let prepared = false;
    try {
      const {prepareSticker} = await import('./sticker-resize.js');
      const original = file.files[0];
      const body = await prepareSticker(original, sample, square.checked);
      if (sender !== myId || !dialog.open) return;
      if (body.size > 5 * 1024 * 1024) {
        error.textContent = 'Não foi possível reduzir a animação para 5 MB neste navegador.';
        return;
      }
      prepared = true;
      save.textContent = 'Salvando…';
      const res = await fetch('/api/stickers/' + name.value + '?square=' + (body === original && square.checked), {
        method: 'POST', headers: {'X-Room-Code': roomCode}, body
      });
      if (!res.ok) {
        error.textContent = [400,409].includes(res.status) ? await res.json() : 'Não foi possível salvar a figurinha.';
        return;
      }
      const sticker = await res.json();
      dialog.close();
      if (sender === myId) {
        onSaved(sticker);
        toast('Figurinha :' + sticker.name + ': salva na galeria.');
      }
    } catch {
      error.textContent = prepared ? 'Falha de comunicação. Tente novamente.' :
        'Não foi possível redimensionar essa imagem. Confira o arquivo ou tente outro navegador.';
    } finally {
      controls.forEach(control => control.disabled = false);
      save.textContent = 'Salvar';
    }
  };
  return () => dialog.close();
}
