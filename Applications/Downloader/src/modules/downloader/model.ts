export type TorrentState =
  | 'Stopped'
  | 'Paused'
  | 'Starting'
  | 'Downloading'
  | 'Seeding'
  | 'Hashing'
  | 'HashingPaused'
  | 'Stopping'
  | 'Error'
  | 'Metadata'
  | 'FetchingHashes';

export type Priority = 'off' | 'low' | 'normal' | 'high';

export interface TorrentSummary {
  id: string;
  name: string | null;
  size: number;
  progress: number;
  state: TorrentState;
  downloadRate: number;
  uploadRate: number;
  downloaded: number;
  uploaded: number;
  seeds: number;
  peers: number;
  etaSeconds: number | null;
  error: string | null;
  addedAt: string;
  completedAt: string | null;
  downloadDirectory: string;
  hasMetadata: boolean;
  trackers: string[];
}

export interface TorrentFile {
  index: number;
  path: string;
  length: number;
  downloaded: number;
  progress: number;
  priority: Priority;
}

export interface TorrentTracker {
  uri: string;
  status: string;
  message: string | null;
  secondsSinceAnnounce: number;
}

export interface TorrentDetails {
  summary: TorrentSummary;
  files: TorrentFile[];
  trackers: TorrentTracker[];
  downloadLimit: number;
  uploadLimit: number;
  maximumConnections: number;
}

export interface DownloaderPreferences {
  downloadDirectory: string;
  downloadLimit: number;
  uploadLimit: number;
  allowDht: boolean;
  allowLocalPeerDiscovery: boolean;
  listenPort: number;
}

export interface DownloaderStats {
  downloadRate: number;
  uploadRate: number;
  downloaded: number;
  uploaded: number;
  downloading: number;
  seeding: number;
  paused: number;
  total: number;
}

export interface DownloaderState {
  torrents: TorrentSummary[];
  stats: DownloaderStats;
  preferences: DownloaderPreferences;
}

export type Filter = 'all' | 'downloading' | 'seeding' | 'paused' | 'completed';

export interface AddTorrentRequest {
  source: string;
  downloadDirectory?: string | null;
}

export interface FilePriorityRequest {
  index: number;
  priority: Priority;
}

export interface TorrentLimitsRequest {
  downloadRate: number;
  uploadRate: number;
}

export interface TrackerRequest {
  uri: string;
}

export interface PreferencesRequest {
  downloadDirectory?: string | null;
  downloadLimit?: number | null;
  uploadLimit?: number | null;
  allowDht?: boolean | null;
  allowLocalPeerDiscovery?: boolean | null;
  listenPort?: number | null;
}
