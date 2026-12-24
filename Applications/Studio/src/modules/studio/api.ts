import type { Project, ProjectSummary } from './model';

const prefix = '/api/atomic-studio';

async function request(path: string, init?: RequestInit): Promise<Response> {
  const response = await fetch(`${prefix}/${path}`, init);
  if (!response.ok && path.startsWith('capture')) {
    const error = await response.json().catch(() => null) as { message?: string } | null;
    throw new Error(error?.message ?? `The recording backend returned an error (${response.status}).`);
  }
  if (!response.ok) {
    throw new Error(`Project storage request failed (${response.status}). Your draft is retained.`);
  }
  return response;
}

export const listProjects = async (): Promise<ProjectSummary[]> => (await request('projects')).json();
export const readProject = async (id: string): Promise<Project> => (await request(`projects/${id}`)).json();

async function projectFileRequest(file: StudioProjectFile, suffix = '', init?: RequestInit): Promise<Response> {
  const response = await fetch(`${prefix}/project-file/${file.id}${suffix}`, init);
  if (!response.ok) {
    const error = await response.json().catch(() => null) as { message?: string } | null;
    throw new Error(error?.message ?? `Project file request failed (${response.status}).`);
  }
  return response;
}

export const openProjectFile = async (file: StudioProjectFile): Promise<Project> => (await projectFileRequest(file)).json();
export const readProjectAudio = async (file: StudioProjectFile, id: string): Promise<ArrayBuffer> =>
  (await projectFileRequest(file, `/assets/${id}`)).arrayBuffer();
export async function writeProjectFile(file: StudioProjectFile, project: Project, assets: ReadonlyMap<string, ArrayBuffer>): Promise<void> {
  const body = new FormData();
  body.append('project.json', new Blob([JSON.stringify(project)], { type: 'application/json' }), 'project.json');
  for (const id of new Set(project.tracks.flatMap(track => track.clips.map(clip => clip.assetId)))) {
    const bytes = assets.get(id);
    if (!bytes) throw new Error('A clip references missing audio. The project was not saved.');
    body.append(`audio/${id}.wav`, new Blob([bytes], { type: 'audio/wav' }), `${id}.wav`);
  }
  await projectFileRequest(file, '', { method: 'PUT', body });
}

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
