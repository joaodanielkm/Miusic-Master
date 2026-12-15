// Mantém a área central exibida pela prévia, sem ampliar arquivos pequenos.
function renderer(width, height, square, maxSide) {
  const w = square ? Math.min(width, height) : width;
  const h = square ? w : height;
  const scale = Math.min(1, maxSide / Math.max(w, h));
  const canvas = document.createElement('canvas');
  canvas.width = Math.max(1, Math.round(w * scale));
  canvas.height = Math.max(1, Math.round(h * scale));
  const ctx = canvas.getContext('2d', {willReadFrequently: true});
  ctx.imageSmoothingQuality = 'high';
  return source => {
    ctx.clearRect(0, 0, canvas.width, canvas.height);
    ctx.drawImage(source, (width - w) / 2, (height - h) / 2, w, h,
      0, 0, canvas.width, canvas.height);
    return canvas;
  };
}

const maxBytes = 5 * 1024 * 1024;

async function resizeAnimation(decoder, track, square, size) {
  const {GIFEncoder, quantize, applyPalette} = await import('./vendor/gifenc/gifenc.esm.js');
  const gif = GIFEncoder();
  const step = Math.ceil(track.frameCount / 100);
  let draw;
  for (let i = 0; i < track.frameCount; i += step) {
    const {image} = await decoder.decode({frameIndex: i});
    try {
      draw ??= renderer(image.displayWidth, image.displayHeight, square, size);
      const canvas = draw(image);
      const {width, height} = canvas;
      const pixels = canvas.getContext('2d').getImageData(0, 0, width, height).data;
      const format = 'rgba4444';
      const palette = quantize(pixels, 256, {format, oneBitAlpha: true});
      const transparentIndex = palette.findIndex(color => color[3] === 0);
      gif.writeFrame(applyPalette(pixels, palette, format), width, height, {
        palette, transparent: transparentIndex >= 0, transparentIndex, dispose: 2,
        repeat: track.repetitionCount === Infinity ? 0 : track.repetitionCount || -1,
        delay: (image.duration || 100000) / 1000 * Math.min(step, track.frameCount - i)
      });
    } finally {
      image.close();
    }
  }
  gif.finish();
  return new Blob([gif.bytes()], {type: 'image/gif'});
}

export async function prepareSticker(file, preview, square) {
  await preview.decode();
  const {naturalWidth: width, naturalHeight: height} = preview;
  const header = new Uint8Array(await file.slice(0, 32).arrayBuffer());
  const animated = file.type === 'image/gif' ||
    (file.type === 'image/webp' && header[12] === 86 && header[15] === 88 && (header[20] & 2));
  if (animated) {
    // Sem decodificador de animação, preserve os quadros para o servidor.
    if (!window.ImageDecoder || !await ImageDecoder.isTypeSupported(file.type)) return file;
    const decoder = new ImageDecoder({type: file.type, data: await file.arrayBuffer()});
    try {
      await decoder.tracks.ready;
      const track = decoder.tracks.selectedTrack;
      if (file.size <= maxBytes && Math.max(width, height) <= 4096 &&
          track.frameCount <= 100 && width * height * track.frameCount <= 20000000) return file;
      for (const size of [384, 160]) {
        const blob = await resizeAnimation(decoder, track, square, size);
        if (blob.size <= maxBytes) return blob;
      }
      throw new Error('Animação muito grande');
    } finally {
      decoder.close();
    }
  }
  const canvas = renderer(width, height, square, 384)(preview);
  return new Promise((resolve, reject) => canvas.toBlob(blob => {
    if (blob) resolve(blob);
    else reject(new Error('Falha ao converter imagem'));
  }, 'image/png'));
}
