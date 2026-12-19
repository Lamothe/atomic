import readline from 'node:readline';
import { pathToFileURL } from 'node:url';

const send = process.stdout.write.bind(process.stdout);
console.log = console.info = console.warn = console.error = (...items) => {
  process.stderr.write(items.join(' ') + '\n');
};

const lines = readline.createInterface({ input: process.stdin });
try {
  for await (const line of lines) {
    const request = JSON.parse(line);
    const { default: plugin } = await import(pathToFileURL(request.path).href);
    const { id, name, description = '', run } = plugin;
    if (!/^[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}$/.test(id) || typeof id !== 'string' ||
        typeof name !== 'string' || !name.trim() || name.length > 80 ||
        typeof description !== 'string' || description.length > 300 || typeof run !== 'function') {
      throw new Error('Invalid plugin metadata.');
    }
    if (request.operation === 'run' && request.id !== id) throw new Error('The plugin ID changed.');
    const result = request.operation === 'inspect'
      ? { info: { id, name, description } }
      : { text: String(await run(Object.freeze(request.page)) ?? '').slice(0, 8000) };
    send(JSON.stringify(result) + '\n');
    break;
  }
} catch {
  send(JSON.stringify({ error: 'The JavaScript plugin failed. Check its module and exported plugin object.' }) + '\n');
  process.exitCode = 1;
} finally {
  lines.close();
}
