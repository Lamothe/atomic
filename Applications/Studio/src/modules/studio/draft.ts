import { deleteDB, openDB } from 'idb';
import type { Project } from './model';
export interface Draft { project: Project; assets: [string, ArrayBuffer][]; dirty: boolean; fileId?: string; assetScope?: string }
const database = openDB('atomic-studio', 2, { upgrade: db => {
  if (!db.objectStoreNames.contains('drafts')) db.createObjectStore('drafts');
  if (!db.objectStoreNames.contains('assets')) db.createObjectStore('assets');
} });
const owner = 'desktop';
let legacyMigrated = false;
async function migrateLegacyDraft(): Promise<void> {
  if (legacyMigrated) return;
  legacyMigrated = true;
  const db = await database;
  if (await db.get('drafts', owner) !== undefined) return;
  let legacy;
  try {
    legacy = await openDB('audio-studio');
    const saved = await legacy.get('drafts', owner) as (Draft & { assetIds?: string[] }) | undefined;
    if (!saved) return;
    const assets: [string, ArrayBuffer][] = saved.assets ?? [];
    for (const id of saved.assetIds ?? []) {
      const bytes = await legacy.get('assets', saved.assetScope ? [owner, saved.assetScope, id] : [owner, id]) as ArrayBuffer | undefined;
      if (bytes) assets.push([id, bytes]);
    }
    if (assets.length || saved.assetIds) await writeDraft({ ...saved, assets });
    else await db.put('drafts', saved, owner);
  } catch { /* No legacy draft to migrate. */ }
  finally {
    if (legacy) { legacy.close(); await deleteDB('audio-studio').catch(() => {}); }
  }
}

export const readDraft = async (): Promise<Draft | undefined> => {
  await migrateLegacyDraft();
  const db = await database;
  const saved = await db.get('drafts', owner) as (Draft & { assetIds?: string[] }) | undefined;
  if (!saved) return undefined;
  const assets: [string, ArrayBuffer][] = saved.assets ?? [];
  for (const id of saved.assetIds ?? []) {
    const bytes = await db.get('assets', saved.assetScope ? [owner, saved.assetScope, id] : [owner, id]) as ArrayBuffer | undefined;
    if (bytes) assets.push([id, bytes]);
  }
  return { ...saved, assets };
};
export const writeDraft = async (draft: Draft): Promise<void> => {
  const db = await database;
  const tx = db.transaction(['drafts', 'assets'], 'readwrite');
  const store = tx.objectStore('assets'); const ids = new Set(draft.assets.map(([id]) => id));
  const scope = draft.assetScope;
  for (const [id, bytes] of draft.assets) {
    // GUID assets are immutable; existence check avoids repeatedly cloning large blobs.
    const key = scope ? [owner, scope, id] : [owner, id];
    if (await store.getKey(key) === undefined) await store.put(bytes, key);
  }
  for (const existing of await store.getAllKeys()) {
    if (!Array.isArray(existing) || existing[0] !== owner) continue;
    const id = existing[scope ? 2 : 1];
    const keep = typeof id === 'string' && ids.has(id) && (scope ? existing[1] === scope : existing.length === 2);
    if (!keep) await store.delete(existing);
  }
  await tx.objectStore('drafts').put({ project: draft.project, dirty: draft.dirty, fileId: draft.fileId, assetScope: scope, assetIds: [...ids] }, owner);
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
