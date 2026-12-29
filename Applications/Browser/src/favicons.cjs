const iconSize = 32;
const pngSignature = Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]);
const maxInputSize = 96 * 1024;

// Run decoding in the page's sandbox so favicon requests follow Chromium's web policies.
async function readFavicon(origin, candidatesFor, limit, size) {
  if (location.origin !== origin) return null;
  // Electron does not emit page-favicon-updated again when the URLs are unchanged.
  const links = document.querySelectorAll('link[rel~="icon" i][href]:not([href=""])');
  const urls = Array.prototype.slice.call(links, 0, 12).map(link => link.href);
  const signal = AbortSignal.timeout(4500);
  for (const candidate of candidatesFor(origin, urls)) {
    try {
      const response = await fetch(candidate, { credentials: 'omit', referrerPolicy: 'no-referrer', signal });
      if (!response.ok || !response.body) continue;
      const kind = response.headers.get('content-type')?.split(';')[0].trim();
      if (kind && !kind.startsWith('image/') && kind !== 'application/octet-stream') continue;
      const chunks = [];
      let length = 0;
      for await (const chunk of response.body) {
        length += chunk.length;
        if (length > limit) break;
        chunks.push(chunk);
      }
      if (!length || length > limit) continue;
      const blob = new Blob(chunks, { type: kind });
      let image;
      let objectUrl;
      try {
        try {
          image = await createImageBitmap(blob);
        } catch (error) {
          if (kind !== 'image/svg+xml') throw error;
          // ImageBitmap cannot decode SVGs that only specify a viewBox.
          objectUrl = URL.createObjectURL(blob);
          image = new Image();
          image.src = objectUrl;
          await image.decode();
        }
        const canvas = new OffscreenCanvas(size, size);
        const scale = size / Math.max(image.width, image.height);
        const width = Math.max(1, Math.round(image.width * scale));
        const height = Math.max(1, Math.round(image.height * scale));
        canvas.getContext('2d').drawImage(image, Math.floor((size - width) / 2), Math.floor((size - height) / 2), width, height);
        const png = await canvas.convertToBlob({ type: 'image/png' });
        return Array.from(new Uint8Array(await png.arrayBuffer()));
      } finally {
        image?.close?.();
        if (objectUrl) URL.revokeObjectURL(objectUrl);
      }
    } catch {
      if (signal.aborted) break;
    }
  }
  return null;
}

function faviconCandidates(origin, urls) {
  const icons = urls.flatMap(url => {
    if (typeof url !== 'string' || url.length > 130_000) return [];
    if (/^data:image\//i.test(url)) return [url];
    try {
      const parsed = new URL(url);
      if (['http:', 'https:'].includes(parsed.protocol) && !parsed.username && !parsed.password) return [parsed.href];
    } catch { /* Invalid URL. */ }
    return [];
  }).slice(0, 4);
  return [...new Set([...icons, new URL('/favicon.ico', origin).href])];
}

async function loadFavicon(contents, origin) {
  const result = await contents.executeJavaScriptInIsolatedWorld(1003, [{
    code: `(${readFavicon.toString()})(${JSON.stringify(origin)}, ${faviconCandidates.toString()}, ${maxInputSize}, ${iconSize})`
  }]).catch(() => null);
  if (!Array.isArray(result) || result.length > 16_384) return null;
  const image = Buffer.from(result);
  return image.subarray(0, 8).equals(pngSignature) ? image : null;
}

module.exports = { faviconCandidates, loadFavicon };
