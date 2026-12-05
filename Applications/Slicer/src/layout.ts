import { machine } from '../machine.mjs';
import { rotatePart, type Part } from './model.ts';

interface Rect { x: number; y: number; w: number; h: number }
interface Placement { rect: Rect; turned: boolean }
const { left, right, front, back, gap } = machine.plate;
const epsilon = 0.001;

const intersects = (a: Rect, b: Rect) =>
  a.x < b.x + b.w - epsilon && a.x + a.w > b.x + epsilon &&
  a.y < b.y + b.h - epsilon && a.y + a.h > b.y + epsilon;

const contains = (a: Rect, b: Rect) =>
  b.x >= a.x - epsilon && b.y >= a.y - epsilon &&
  b.x + b.w <= a.x + a.w + epsilon && b.y + b.h <= a.y + a.h + epsilon;

function subtract(rect: Rect, used: Rect) {
  if (!intersects(rect, used)) return [rect];
  const right = rect.x + rect.w;
  const top = rect.y + rect.h;
  return [
    { ...rect, w: used.x - rect.x },
    { ...rect, x: used.x + used.w, w: right - used.x - used.w },
    { ...rect, h: used.y - rect.y },
    { ...rect, y: used.y + used.h, h: top - used.y - used.h },
  ].filter(({ w, h }) => w > epsilon && h > epsilon);
}

function pack(parts: Part[]) {
  let free: Rect[] = [{ x: left, y: front, w: right - left + gap, h: back - front + gap }];
  const packed = new Map<number, Placement>();
  for (const part of parts) {
    if (part.bounds.size.z > machine.height + epsilon) continue;
    const { x: width, y: depth } = part.bounds.size;
    let best: Placement | undefined;
    let short = Infinity;
    let long = Infinity;
    for (const turned of [false, true]) {
      const w = (turned ? depth : width) + gap;
      const h = (turned ? width : depth) + gap;
      for (const slot of free) {
        const dw = slot.w - w;
        const dh = slot.h - h;
        if (dw < -epsilon || dh < -epsilon) continue;
        const shortSide = Math.min(dw, dh);
        const longSide = Math.max(dw, dh);
        if (shortSide < short - epsilon || Math.abs(shortSide - short) <= epsilon && longSide < long - epsilon) {
          best = { rect: { x: slot.x, y: slot.y, w, h }, turned };
          short = shortSide;
          long = longSide;
        }
      }
    }
    if (!best) continue;
    packed.set(part.id, best);
    const remaining = free.flatMap(slot => subtract(slot, best.rect));
    free = remaining.filter((slot, index) => !remaining.some((other, otherIndex) =>
      otherIndex !== index && contains(other, slot) && (otherIndex < index || !contains(slot, other)),
    ));
  }
  return packed;
}

export function autoFit(parts: Part[]): Part[] {
  if (!parts.length) return parts;
  const area = (p: Part) => p.bounds.size.x * p.bounds.size.y;
  const longSide = (p: Part) => Math.max(p.bounds.size.x, p.bounds.size.y);
  const shortSide = (p: Part) => Math.min(p.bounds.size.x, p.bounds.size.y);
  const orders = [area, longSide, shortSide, (p: Part) => -area];
  let best = new Map<number, Placement>();
  let bestArea = 0;
  for (const rank of orders) {
    const packed = pack([...parts].sort((a, b) => rank(b) - rank(a)));
    const packedArea = parts.reduce((sum, part) => sum + (packed.has(part.id) ? area(part) : 0), 0);
    if (packed.size > best.size || packed.size === best.size && packedArea > bestArea) {
      best = packed;
      bestArea = packedArea;
    }
    if (best.size === parts.length) break;
  }

  const rectangles = [...best.values()].map(item => item.rect);
  const maxX = Math.max(left, ...rectangles.map(rect => rect.x + rect.w - gap));
  const maxY = Math.max(front, ...rectangles.map(rect => rect.y + rect.h - gap));
  const padX = (right - maxX) / 2;
  const padY = (back - maxY) / 2;
  let overflowX: number = machine.width + gap;
  return parts.map(part => {
    const placement = best.get(part.id);
    if (!placement) {
      const x = overflowX + part.bounds.size.x / 2;
      overflowX += part.bounds.size.x + gap;
      return { ...part, x, y: machine.depth / 2 };
    }
    const { rect, turned } = placement;
    const oriented = turned ? rotatePart(part, 'Z', 90) : part;
    return { ...oriented, x: rect.x + (rect.w - gap) / 2 + padX, y: rect.y + (rect.h - gap) / 2 + padY };
  });
}

function footprint(part: Part): Rect {
  const { x: w, y: h } = part.bounds.size;
  return { x: part.x - w / 2, y: part.y - h / 2, w, h };
}

export function plateIssues(parts: Part[]) {
  const issues = new Map<number, string>();
  const full = { x: left, y: front, w: right - left, h: back - front };
  for (const [index, part] of parts.entries()) {
    const rect = footprint(part);
    if (part.bounds.size.z > machine.height + epsilon) issues.set(part.id, 'Over maximum height');
    else if (!contains(full, rect)) issues.set(part.id, 'Outside the printable area');
    for (const other of parts.slice(0, index)) {
      const second = footprint(other);
      if (intersects({ ...rect, w: rect.w + gap, h: rect.h + gap }, { ...second, w: second.w + gap, h: second.h + gap })) {
        if (!issues.has(part.id)) issues.set(part.id, 'Too close to another part');
        if (!issues.has(other.id)) issues.set(other.id, 'Too close to another part');
      }
    }
  }
  return issues;
}
