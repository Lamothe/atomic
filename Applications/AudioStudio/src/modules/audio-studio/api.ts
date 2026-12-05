import type { Project, ProjectSummary } from './model';

const prefix = '/api/audio-studio';
interface ProjectRevision { project: Project; revision: string }

async function request(path: string, init?: RequestInit): Promise<Response> {
  const response = await fetch(`${prefix}/${path}`, init);
  if (response.status === 412) {
    throw new Error('The saved project has changed. Your draft is retained. Save a copy or reopen the saved project.');
  }
  if (!response.ok && path.startsWith('capture')) {
    const error = await response.json().catch(() => null) as { message?: string } | null;
    throw new Error(error?.message ?? `The recording backend returned an error (${response.status}).`);
  }
  if (!response.ok) {
    throw new Error(`Project storage request failed (${response.status}). Your draft is retained.`);
  }
  return response;
}

async function document(response: Response): Promise<ProjectRevision> {
  const revision = response.headers.get('ETag');
  if (!revision) throw new Error('The backend did not return a project revision.');
  return { project: await response.json() as Project, revision };
}

export const listProjects = async (): Promise<ProjectSummary[]> => (await request('projects')).json();
export const readProject = async (id: string): Promise<ProjectRevision> => document(await request(`projects/${id}`));
export const saveProject = async (project: Project, revision: string | null): Promise<ProjectRevision> =>
  document(await request(`projects/${project.id}`, {
    method: 'PUT',
    body: JSON.stringify(project),
    headers: { 'Content-Type': 'application/json', ...(revision ? { 'If-Match': revision } : { 'If-None-Match': '*' }) },
  }));
export const uploadAsset = async (buffer: ArrayBuffer): Promise<string> => {
  const response = await request('assets', { method: 'POST', body: new Blob([buffer], { type: 'audio/wav' }) });
  return ((await response.json()) as { id: string }).id;
};
export const readAsset = async (id: string): Promise<ArrayBuffer> => (await request(`assets/${id}`)).arrayBuffer();

export interface CaptureSource { name: string; label: string; channels: string[] }
export interface CaptureTake {
  sampleRate: number;
  frames: number;
  assets: { channel: number; assetId: string; peak: number }[];
}

export const captureSources = async (): Promise<CaptureSource[]> => (await request('capture/sources')).json();
export const startCapture = async (source: string, channels: number[], maxFrames: number): Promise<{ id: string }> =>
  (await request('capture', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ source, channels, maxFrames }),
  })).json();
export const captureFinished = async (id: string): Promise<boolean> =>
  ((await (await request(`capture/${id}`)).json()) as { finished: boolean }).finished;
export const stopCapture = async (id: string): Promise<CaptureTake> =>
  (await request(`capture/${id}/stop`, { method: 'POST' })).json();

export interface CaptureInput {
  name: string;
  label: string;
  activePort: string | null;
  ports: { name: string; label: string }[];
  percent: number | null;
}

export interface CaptureMixerState { defaultSource: string; inputs: CaptureInput[] }

export const readCaptureMixer = async (): Promise<CaptureMixerState> => (await request('capture/mixer')).json();
function changeCaptureMixer(path: string, body: object): Promise<Response> {
  return request(`capture/mixer/${path}`, {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
}
export const setCaptureGain = (source: string, percent: number): Promise<Response> =>
  changeCaptureMixer('gain', { source, percent });
export const setCaptureRoute = (source: string, port: string | null, makeDefault: boolean): Promise<Response> =>
  changeCaptureMixer('route', { source, port, makeDefault });

export async function streamMonitor(source: string, rate: number, signal: AbortSignal): Promise<ReadableStream<Uint8Array>> {
  const query = new URLSearchParams({ source, rate: String(rate) });
  const response = await request(`capture/monitor?${query}`, { signal });
  if (!response.body) throw new Error('No live audio stream was returned.');
  return response.body;
}
