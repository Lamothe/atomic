const { existsSync } = require('node:fs');
const path = require('node:path');
const { runJson } = require('./child-json.cjs');

const pluginHost = path.join(__dirname, '..', 'sdk', 'Atomic.PluginHost', 'bin', 'Release', 'net10.0', 'Atomic.PluginHost.dll');
const sample = path.join(__dirname, '..', 'sdk', 'samples', 'PageTitle', 'bin', 'Release', 'net10.0', 'PageTitle.dll');
const jsSample = path.join(__dirname, '..', 'sdk', 'samples', 'page-reference.mjs');

function invokePlugin(request) {
  const options = { label: 'the plugin host', milliseconds: 10_000, limit: 40_000 };
  const extension = path.extname(request.path).toLowerCase();
  if (['.js', '.mjs', '.ts', '.mts'].includes(extension)) {
    return runJson('node', [path.join(__dirname, 'node-plugin.mjs')], request, options);
  }
  if (extension !== '.dll') throw new Error('Choose a JavaScript, TypeScript, or .NET plugin.');
  if (!existsSync(pluginHost)) throw new Error('Build the .NET plugin host with npm run build:plugins.');
  return runJson('dotnet', [pluginHost], request, options);
}

module.exports = { invokePlugin, sample, jsSample, pluginHost };
