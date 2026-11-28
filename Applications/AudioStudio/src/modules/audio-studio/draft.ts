import { openDB } from 'idb';
import type { Project } from './model';
export interface Draft { project: Project; assets: [string, ArrayBuffer][]; dirty: boolean; revision: string | null; uploaded: string[] }
const database = openDB('audio-studio', 2, { upgrade: db => {
  if (!db.objectStoreNames.contains('drafts')) db.createObjectStore('drafts');
  if (!db.objectStoreNames.contains('assets')) db.createObjectStore('assets');
} });
const owner = 'desktop';
export const readDraft = async (): Promise<Draft | undefined> => {
  const db = await database;
  const saved = await db.get('drafts', owner) as (Draft & { assetIds?: string[] }) | undefined;
  if (!saved) return undefined;
  const assets: [string, ArrayBuffer][] = saved.assets ?? [];
  for (const id of saved.assetIds ?? []) {
    const bytes = await db.get('assets', [owner, id]) as ArrayBuffer | undefined;
    if (bytes) assets.push([id, bytes]);
  }
  return { ...saved, assets, revision: saved.revision ?? null, uploaded: saved.uploaded ?? [] };
};
export const writeDraft = async (draft: Draft): Promise<void> => {
  const db = await database;
  const tx = db.transaction(['drafts', 'assets'], 'readwrite');
  const store = tx.objectStore('assets'); const ids = new Set(draft.assets.map(([id]) => id));
  for (const [id, bytes] of draft.assets) {
    // GUID assets are immutable; existence check avoids repeatedly cloning large blobs.
    if (await store.getKey([owner, id]) === undefined) await store.put(bytes, [owner, id]);
  }
  for (const existing of await store.getAllKeys()) {
    if (Array.isArray(existing) && existing[0] === owner && typeof existing[1] === 'string' && !ids.has(existing[1])) await store.delete(existing);
  }
  await tx.objectStore('drafts').put({ project: draft.project, dirty: draft.dirty, revision: draft.revision, uploaded: draft.uploaded, assetIds: [...ids] }, owner);
  await tx.done;
};

export async function deleteDraft(): Promise<void> {
  const db = await database;
  const tx = db.transaction(['drafts', 'assets'], 'readwrite');
  const store = tx.objectStore('assets');
  for (const key of await store.getAllKeys()) {
    if (Array.isArray(key) && key[0] === owner) await store.delete(key);
  }
  await tx.objectStore('drafts').delete(owner);
  await tx.done;
}
