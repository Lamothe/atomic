const { spawn } = require('node:child_process');

function runJson(executable, args, request, { label, milliseconds, limit }) {
  return new Promise((resolve, reject) => {
    const child = spawn(executable, args, { stdio: ['pipe', 'pipe', 'ignore'], windowsHide: true });
    const output = [];
    let size = 0;
    const timer = setTimeout(() => {
      child.kill('SIGKILL');
      reject(new Error(`${label} timed out.`));
    }, milliseconds);

    child.stdout.on('data', chunk => {
      size += chunk.length;
      if (size > limit) {
        child.kill('SIGKILL');
        reject(new Error(`${label} returned too much data.`));
      } else {
        output.push(chunk);
      }
    });
    child.stdin.on('error', () => {});
    child.once('error', () => {
      clearTimeout(timer);
      reject(new Error(`Could not start ${label}.`));
    });
    child.once('close', code => {
      clearTimeout(timer);
      try {
        const response = JSON.parse(Buffer.concat(output).toString('utf8'));
        if (response.error) return reject(new Error(response.error));
        if (code === 0) return resolve(response);
      } catch {
        // A terminated worker may leave partial output.
      }
      reject(new Error(`${label} did not return a result.`));
    });
    child.stdin.end(JSON.stringify(request) + '\n');
  });
}

module.exports = { runJson };
