import type { Filter, TorrentState } from './model';

const units = ['B', 'KB', 'MB', 'GB', 'TB', 'PB'];

export function formatBytes(value: number): string {
  if (!Number.isFinite(value) || value <= 0) return '0 B';
  let amount = value;
  let unit = 0;
  while (amount >= 1024 && unit < units.length - 1) {
    amount /= 1024;
    unit += 1;
  }
  const digits = amount >= 100 ? 0 : amount >= 10 ? 1 : 2;
  return `${Number(amount.toFixed(digits))} ${units[unit]}`;
}

export function formatSpeed(bytesPerSecond: number): string {
  return bytesPerSecond > 0 ? `${formatBytes(bytesPerSecond)}/s` : '—';
}

export function formatEta(seconds: number | null | undefined): string {
  if (seconds === null || seconds === undefined || !Number.isFinite(seconds) || seconds < 0) return '—';
  if (seconds < 60) return '<1m';
  const minutes = Math.floor(seconds / 60);
  if (minutes < 60) return `${minutes}m`;
  const hours = Math.floor(minutes / 60);
  const rest = minutes % 60;
  if (hours < 24) return rest === 0 ? `${hours}h` : `${hours}h ${rest}m`;
  const days = Math.floor(hours / 24);
  return `${days}d ${hours % 24}h`;
}

export function formatRatio(uploaded: number, downloaded: number): string {
  if (downloaded <= 0) return '—';
  return (uploaded / downloaded).toFixed(2);
}

export function statusLabel(state: TorrentState): string {
  switch (state) {
    case 'Downloading': return 'Downloading';
    case 'Seeding': return 'Seeding';
    case 'Hashing': return 'Checking';
    case 'HashingPaused': return 'Check paused';
    case 'FetchingHashes': return 'Verifying';
    case 'Metadata': return 'Getting metadata';
    case 'Paused': return 'Paused';
    case 'Stopped': return 'Stopped';
    case 'Error': return 'Error';
    case 'Starting': return 'Starting';
    case 'Stopping': return 'Stopping';
    default: return state;
  }
}

export function statusTone(state: TorrentState): string {
  if (state === 'Seeding') return 'up';
  if (state === 'Downloading' || state === 'Hashing' || state === 'FetchingHashes' || state === 'Starting') return 'down';
  if (state === 'Error') return 'error';
  if (state === 'Paused' || state === 'HashingPaused' || state === 'Stopped') return 'idle';
  return 'idle';
}

export function matchesFilter(filter: Filter, state: TorrentState, progress: number): boolean {
  switch (filter) {
    case 'downloading': return state === 'Downloading' || state === 'Hashing' || state === 'FetchingHashes' || state === 'Metadata' || state === 'Starting';
    case 'seeding': return state === 'Seeding';
    case 'paused': return state === 'Paused' || state === 'HashingPaused' || state === 'Stopped';
    case 'completed': return progress >= 100;
    default: return true;
  }
}

export function magnetLinks(text: string): string[] {
  return text
    .split(/\s+/)
    .map(value => value.trim())
    .filter(value => /^magnet:\?/i.test(value));
}

export function isMagnet(value: string): boolean {
  return /^magnet:\?/i.test(value.trim());
}
