import { isAbsolute } from 'node:path';
import { fileURLToPath } from 'node:url';

export function sourcesFromArgs(args) {
  return args.flatMap(argument => {
    // GTK can add an empty authority and path when launching a desktop entry.
    const magnet = argument.replace(/^magnet:\/\/\/\?/i, 'magnet:?');
    if (/^magnet:\?/i.test(magnet)) return [magnet];
    let path = argument;
    if (/^file:/i.test(path)) {
      try { path = fileURLToPath(path); } catch { return []; }
    }
    return isAbsolute(path) && /\.torrent$/i.test(path) ? [path] : [];
  });
}
