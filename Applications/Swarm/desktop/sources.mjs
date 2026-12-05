import { isAbsolute } from 'node:path';
import { fileURLToPath } from 'node:url';

export function sourcesFromArgs(args) {
  return args.flatMap(argument => {
    if (/^magnet:\?/i.test(argument)) return [argument];
    let path = argument;
    if (/^file:/i.test(path)) {
      try { path = fileURLToPath(path); } catch { return []; }
    }
    return isAbsolute(path) && /\.torrent$/i.test(path) ? [path] : [];
  });
}
