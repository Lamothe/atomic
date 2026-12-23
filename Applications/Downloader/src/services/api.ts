import type {
  AddTorrentRequest,
  FilePriorityRequest,
  PreferencesRequest,
  DownloaderState,
  TorrentDetails,
  TorrentLimitsRequest,
  TorrentSummary,
  TrackerRequest,
} from '../modules/downloader/model';

async function request<T>(path: string, options?: RequestInit): Promise<T> {
  const response = await fetch(`/api/${path}`, options);
  if (!response.ok) {
    const error = await response.json().catch(() => null);
    throw new Error(error?.error ?? `Request failed (${response.status})`);
  }
  if (response.status === 204 || response.headers.get('content-length') === '0') return undefined as T;
  return response.json();
}

function json(method: string, body: unknown): RequestInit {
  return { method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) };
}

export const api = {
  state: () => request<DownloaderState>('state'),
  details: (id: string) => request<TorrentDetails>(`details/${encodeURIComponent(id)}`),
  add: (body: AddTorrentRequest) => request<TorrentSummary>('torrents', json('POST', body)),
  action: (id: string, action: string) =>
    request<void>(`torrents/${encodeURIComponent(id)}/${action}`, { method: 'POST' }),
  all: (action: string) => request<void>(`all/${action}`, { method: 'POST' }),
  remove: (id: string, deleteData: boolean) =>
    request<void>(`torrents/${encodeURIComponent(id)}?deleteData=${deleteData}`, { method: 'DELETE' }),
  priority: (id: string, body: FilePriorityRequest) =>
    request<TorrentDetails>(`torrents/${encodeURIComponent(id)}/files`, json('PUT', body)),
  limits: (id: string, body: TorrentLimitsRequest) =>
    request<TorrentDetails>(`torrents/${encodeURIComponent(id)}/limits`, json('PUT', body)),
  tracker: (id: string, body: TrackerRequest) =>
    request<TorrentDetails>(`torrents/${encodeURIComponent(id)}/trackers`, json('POST', body)),
  settings: (body: PreferencesRequest) => request<DownloaderState>('settings', json('PUT', body)),
};
