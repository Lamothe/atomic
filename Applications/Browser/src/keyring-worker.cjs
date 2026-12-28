const { app, safeStorage } = require('electron');
const { stdin, stdout } = require('node:process');
const { useStorage } = require('./keyring.cjs');

// Use the Browser's keyring identity with a separate Chromium profile.
// Exchange secrets over private stdio pipes, never on the command line.
app.setName('ATOMIC Browser');
app.enableSandbox();

(async () => {
  let response;
  try {
    await app.whenReady();
    const chunks = [];
    for await (const chunk of stdin) chunks.push(chunk);
    response = useStorage(safeStorage, JSON.parse(Buffer.concat(chunks).toString('utf8')));
  } catch {
    response = { error: 'Could not use the system keyring. Check that it is unlocked.' };
  }
  stdout.write(JSON.stringify(response) + '\n', () => app.exit(response.error ? 1 : 0));
})();
