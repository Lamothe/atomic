import { Box3, BufferGeometry, Matrix4, Quaternion, Vector3 } from 'three';
import { STLLoader } from 'three/addons/loaders/STLLoader.js';
import { machine, maxTriangles } from '../machine.mjs';

export interface Bounds {
  min: Vector3;
  max: Vector3;
  size: Vector3;
}

export interface Part {
  id: number;
  name: string;
  color: string;
  geometry: BufferGeometry;
  triangles: number;
  orientation: Quaternion;
  bounds: Bounds;
  x: number;
  y: number;
}

export type Axis = 'X' | 'Y' | 'Z';
const axes = { X: new Vector3(1, 0, 0), Y: new Vector3(0, 1, 0), Z: new Vector3(0, 0, 1) };
const down = new Vector3(0, 0, -1);
const loader = new STLLoader();
const bedTolerance = 0.035;
const palette = ['#f2ac64', '#68c9ce', '#a99be9', '#e88ca2', '#b7cb76', '#81aef0'];

function exportableStl(buffer: ArrayBuffer) {
  if (buffer.byteLength < 84) throw new Error('The STL is incomplete.');
  const count = new DataView(buffer).getUint32(80, true);
  const binaryLength = 84 + count * 50;
  if (count > 0 && binaryLength <= buffer.byteLength) {
    if (count > maxTriangles) throw new Error('The STL exceeds 2 million triangles.');
    return binaryLength === buffer.byteLength ? buffer : buffer.slice(0, binaryLength);
  }
  const prefix = new TextDecoder().decode(buffer.slice(0, 16));
  if (!/^\s*solid\b/i.test(prefix)) throw new Error('The STL is incomplete or uses an invalid STL format.');
  return buffer;
}

export function createPart(buffer: ArrayBuffer, name: string, id: number): Part {
  const geometry = loader.parse(exportableStl(buffer));
  const positions = geometry.getAttribute('position');
  if (!positions || !positions.count || positions.count % 3 !== 0) {
    throw new Error('The STL contains no complete triangles.');
  }
  if (positions.count / 3 > maxTriangles) throw new Error('The STL exceeds 2 million triangles.');
  if (!positions.array.every(Number.isFinite)) throw new Error('The STL contains invalid coordinates.');

  geometry.computeBoundingBox();
  const box = geometry.boundingBox!;
  const size = box.getSize(new Vector3());
  if (Math.min(size.x, size.y, size.z) <= 0.001) throw new Error('The STL needs three-dimensional geometry.');

  const center = box.getCenter(new Vector3());
  geometry.translate(-center.x, -center.y, -center.z);
  geometry.computeVertexNormals();
  geometry.computeBoundingSphere();
  const part = {
    id, name, geometry,
    color: palette[(id - 1) % palette.length],
    triangles: positions.count / 3,
    orientation: new Quaternion(),
    bounds: boundsFrom(geometry.boundingBox!),
    x: machine.width / 2,
    y: machine.depth / 2,
  };
  // Keep the author's orientation when it already has a base and fits the printer.
  if (fitsBed(part.bounds.size) && contactArea(positions.array, down) > 0.05) return part;
  return findBase(part) ?? part;
}

function boundsFrom(box: Box3): Bounds {
  return { min: box.min.clone(), max: box.max.clone(), size: box.getSize(new Vector3()) };
}

function setOrientation(part: Part, orientation: Quaternion): Part {
  const positions = part.geometry.getAttribute('position');
  const box = new Box3();
  const point = new Vector3();
  const matrix = new Matrix4().makeRotationFromQuaternion(orientation);
  for (let index = 0; index < positions.count; index++) {
    point.fromBufferAttribute(positions, index).applyMatrix4(matrix);
    box.expandByPoint(point);
  }
  return { ...part, orientation, bounds: boundsFrom(box) };
}

export function rotatePart(part: Part, axis: Axis, degrees: number): Part {
  const turn = new Quaternion().setFromAxisAngle(axes[axis], degrees * Math.PI / 180);
  return setOrientation(part, turn.multiply(part.orientation).normalize());
}

export function resetPart(part: Part): Part {
  return { ...part, orientation: new Quaternion(), bounds: boundsFrom(part.geometry.boundingBox!) };
}

function projection(vertices: ArrayLike<number>, index: number, normal: Vector3) {
  return vertices[index] * normal.x + vertices[index + 1] * normal.y + vertices[index + 2] * normal.z;
}

function faceCross(vertices: ArrayLike<number>, index: number, ab: Vector3, ac: Vector3) {
  ab.set(vertices[index + 3] - vertices[index], vertices[index + 4] - vertices[index + 1], vertices[index + 5] - vertices[index + 2]);
  ac.set(vertices[index + 6] - vertices[index], vertices[index + 7] - vertices[index + 1], vertices[index + 8] - vertices[index + 2]);
  return ab.cross(ac);
}

function contactArea(vertices: ArrayLike<number>, normal: Vector3) {
  let lowFace = -Infinity;
  for (let index = 0; index < vertices.length; index += 3) {
    lowFace = Math.max(lowFace, projection(vertices, index, normal));
  }

  const ab = new Vector3();
  const ac = new Vector3();
  let area = 0;
  for (let index = 0; index < vertices.length; index += 9) {
    if (projection(vertices, index, normal) >= lowFace - bedTolerance &&
        projection(vertices, index + 3, normal) >= lowFace - bedTolerance &&
        projection(vertices, index + 6, normal) >= lowFace - bedTolerance) {
      area += Math.abs(faceCross(vertices, index, ab, ac).dot(normal)) / 2;
    }
  }
  return area;
}

function fitsBed(size: Vector3) {
  const { left, right, front, back } = machine.plate;
  return size.z <= machine.height + 0.001 &&
    (size.x <= right - left + 0.001 && size.y <= back - front + 0.001 ||
     size.y <= right - left + 0.001 && size.x <= back - front + 0.001);
}

export function findBase(part: Part): Part | undefined {
  const vertices = part.geometry.getAttribute('position').array;
  const directions = new Map<string, { normal: Vector3; area: number }>();
  const ab = new Vector3();
  const ac = new Vector3();
  for (let index = 0; index < vertices.length; index += 9) {
    const cross = faceCross(vertices, index, ab, ac);
    const area = cross.length() / 2;
    if (area < 1e-6) continue;
    const normal = cross.multiplyScalar(0.5 / area);
    // Group parallel triangles so tessellated faces can compete with single large faces.
    const key = `${Math.round(normal.x * 512)},${Math.round(normal.y * 512)},${Math.round(normal.z * 512)}`;
    const existing = directions.get(key);
    if (existing) existing.area += area;
    else directions.set(key, { normal: normal.clone(), area });
  }

  const current = down.clone().applyQuaternion(part.orientation.clone().invert());
  let best = fitsBed(part.bounds.size) ? part : undefined;
  let bestArea = best ? contactArea(vertices, current) : 0;
  const candidates = [...directions.values()].sort((a, b) => b.area - a.area).slice(0, 16);
  for (const { normal } of candidates) {
    const area = contactArea(vertices, normal);
    if (area <= bestArea + 0.05) continue;
    const rotatedNormal = normal.clone().applyQuaternion(part.orientation);
    const turn = new Quaternion().setFromUnitVectors(rotatedNormal, down);
    const oriented = setOrientation(part, turn.multiply(part.orientation).normalize());
    if (fitsBed(oriented.bounds.size)) {
      bestArea = area;
      best = oriented;
    }
  }
  return bestArea > 0.05 ? best : undefined;
}

export function partOffset(part: Part, point = new Vector3()) {
  const { min, max } = part.bounds;
  return point.set(part.x - (min.x + max.x) / 2, part.y - (min.y + max.y) / 2, -min.z);
}

export function printVertices(part: Part) {
  const vertices = part.geometry.getAttribute('position');
  const result = new Float32Array(vertices.count * 3);
  const matrix = new Matrix4().compose(partOffset(part), part.orientation, new Vector3(1, 1, 1));
  const point = new Vector3();
  for (let index = 0; index < vertices.count; index++) {
    point.fromBufferAttribute(vertices, index).applyMatrix4(matrix).toArray(result, index * 3);
  }
  return result;
}
