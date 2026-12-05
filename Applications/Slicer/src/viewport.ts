import {
  Box3, BoxGeometry, BufferGeometry, CanvasTexture, Color, DirectionalLight, Group, HemisphereLight,
  LineBasicMaterial, LineDashedMaterial, LineLoop, LineSegments, Mesh, MeshBasicMaterial,
  MeshStandardMaterial, OrthographicCamera, PerspectiveCamera, PlaneGeometry, Raycaster, Scene,
  Sprite, SpriteMaterial, Vector2, Vector3, WebGLRenderer,
} from 'three';
import { OrbitControls } from 'three/addons/controls/OrbitControls.js';
import { machine } from '../machine.mjs';
import { partOffset, type Part } from './model.ts';

const { width, depth, height, plate } = machine;
const threeQuarter = new Vector3(0.89, -1.22, 1.03).normalize();
const top = new Vector3(0, -0.0001, 1).normalize();
const bottom = new Vector3(0, -0.0001, -1).normalize();
const center = new Vector3(width / 2, depth / 2, 0);
const up = new Vector3(0, 0, 1);
const cameraRight = new Vector3().crossVectors(up, threeQuarter).normalize();
const cameraUp = new Vector3().crossVectors(threeQuarter, cameraRight);
const fieldOfView = 44;
const halfFovTangent = Math.tan(fieldOfView * Math.PI / 360);
export type View = 'perspective' | 'top' | 'bottom';

function perspectiveDistance(box: Box3, target: Vector3) {
  const corner = new Vector3();
  let distance = 0;
  // Fit all corners in the camera plane, accounting for their different depths.
  for (const x of [box.min.x, box.max.x]) {
    for (const y of [box.min.y, box.max.y]) {
      for (const z of [box.min.z, box.max.z]) {
        corner.set(x, y, z).sub(target);
        const inset = Math.max(Math.abs(corner.dot(cameraRight)) / 0.88, Math.abs(corner.dot(cameraUp)) / 0.78);
        distance = Math.max(distance, corner.dot(threeQuarter) + inset / halfFovTangent);
      }
    }
  }
  return distance;
}

function lines(points: number[][], color: string, opacity = 1, dashed = false) {
  const geometry = new BufferGeometry().setFromPoints(points.map(([x, y, z]) => new Vector3(x, y, z)));
  const material = dashed
    ? new LineDashedMaterial({ color, dashSize: 2.4, gapSize: 2.4, transparent: true, opacity })
    : new LineBasicMaterial({ color, transparent: opacity < 1, opacity });
  const segments = new LineSegments(geometry, material);
  if (dashed) segments.computeLineDistances();
  return segments;
}

function rectangle(x: number, y: number, w: number, d: number, z: number) {
  return [[x, y, z], [x + w, y, z], [x + w, y + d, z], [x, y + d, z]];
}

function outline(points: number[][], color: string, opacity: number) {
  const geometry = new BufferGeometry().setFromPoints(points.map(([x, y, z]) => new Vector3(x, y, z)));
  return new LineLoop(geometry, new LineBasicMaterial({ color, transparent: true, opacity }));
}

function label(value: string, color: string, x: number, y: number, z: number, width = 26) {
  const canvas = document.createElement('canvas');
  canvas.width = 256;
  canvas.height = 64;
  const ctx = canvas.getContext('2d')!;
  ctx.font = '500 41px monospace';
  ctx.textAlign = 'center';
  ctx.textBaseline = 'middle';
  ctx.fillStyle = color;
  ctx.fillText(value, 128, 34);
  const sprite = new Sprite(new SpriteMaterial({ map: new CanvasTexture(canvas), depthWrite: false, toneMapped: false }));
  sprite.position.set(x, y, z);
  sprite.scale.set(width, width / 4, 1);
  return sprite;
}

function buildBed() {
  const bed = new Group();
  const block = new Mesh(new BoxGeometry(width + 3, depth + 3, 4), new MeshBasicMaterial({ color: '#232e3a' }));
  block.position.set(center.x, center.y, -2.15);
  const surface = new Mesh(new PlaneGeometry(width, depth), new MeshBasicMaterial({ color: '#1c2731' }));
  surface.position.copy(center);
  surface.position.z = -0.08;
  const solid = new Group();
  solid.add(block, surface);
  bed.add(solid);

  const minor: number[][] = [];
  const major: number[][] = [];
  for (let distance = 10; distance < width; distance += 10) {
    const group = distance % 50 === 0 || distance === 110 ? major : minor;
    group.push([distance, 0, -0.03], [distance, depth, -0.03]);
    group.push([0, distance, -0.03], [width, distance, -0.03]);
  }
  bed.add(
    lines(minor, '#4d6173', 0.36),
    lines(major, '#627a8d', 0.50),
    outline(rectangle(0, 0, width, depth, 0), '#7b8e9d', 0.82),
  );
  const margin = rectangle(plate.left, plate.front, plate.right - plate.left, plate.back - plate.front, -0.01);
  bed.add(lines([margin[0], margin[1], margin[1], margin[2], margin[2], margin[3], margin[3], margin[0]], '#ad926d', 0.5, true));

  for (const x of [0, width]) {
    for (const y of [0, depth]) {
      const dx = x ? -9 : 9;
      const dy = y ? -9 : 9;
      bed.add(lines([[x + dx, y, 0.03], [x, y, 0.03], [x, y, 0.03], [x, y + dy, 0.03]], '#d9e1ea', 0.95));
    }
  }
  bed.add(
    lines([[width / 2 - 4, depth / 2, 0.02], [width / 2 + 4, depth / 2, 0.02],
      [width / 2, depth / 2 - 4, 0.02], [width / 2, depth / 2 + 4, 0.02]], '#98acbc', 0.75),
    label(`${width} mm`, '#8096a6', width / 2, -13, 0, 48),
    label(`${depth} mm`, '#8096a6', -19, depth / 2, 0, 48),
  );

  const origin = [-7, -7, 0];
  bed.add(
    lines([origin, [17, -7, 0]], '#f29987'),
    lines([origin, [-7, 17, 0]], '#81c9a4'),
    lines([origin, [-7, -7, 24]], '#78ace2'),
    label('X', '#f29987', 23, -7, 0),
    label('Y', '#81c9a4', -7, 23, 0),
    label('Z', '#78ace2', -7, -7, 30),
  );
  return { bed, solid };
}

function buildVolume() {
  const ceiling = rectangle(0, 0, width, depth, height);
  const ground = rectangle(0, 0, width, depth, 0);
  const points = ceiling.flatMap((corner, index) => [corner, ceiling[(index + 1) % 4], corner, ground[index]]);
  const volume = lines(points, '#a0b7ce', 0.52, true);
  volume.visible = false;
  return volume;
}

export function createViewport(host: HTMLElement, select: (id: number | null) => void) {
  const scene = new Scene();
  const perspective = new PerspectiveCamera(fieldOfView, 1, 1, 3200);
  const overhead = new OrthographicCamera(-150, 150, 150, -150, 1, 1800);
  perspective.up.copy(up);
  overhead.up.copy(up);
  let camera: PerspectiveCamera | OrthographicCamera = perspective;
  const renderer = new WebGLRenderer({ alpha: true, antialias: true, preserveDrawingBuffer: false });
  renderer.setClearColor(new Color('#151c26'), 0);
  renderer.setPixelRatio(Math.min(2, window.devicePixelRatio));
  host.append(renderer.domElement);
  renderer.domElement.setAttribute('aria-label', 'Interactive 3D view of the build plate');

  const controls = new OrbitControls<PerspectiveCamera | OrthographicCamera>(camera, renderer.domElement);
  controls.minDistance = 45;
  controls.maxDistance = 1600;
  controls.minZoom = 0.25;
  controls.maxZoom = 8;
  controls.zoomSpeed = 0.85;
  controls.panSpeed = 0.9;
  controls.rotateSpeed = 0.65;

  const partsGroup = new Group();
  const parts = new Map<number, { mesh: Mesh<BufferGeometry, MeshStandardMaterial>; bounds: LineLoop }>();
  const volume = buildVolume();
  const key = new DirectionalLight('#fff1dc', 2.1);
  key.position.set(-80, -120, 280);
  const fill = new DirectionalLight('#a7d0ff', 0.75);
  fill.position.set(250, 230, 120);
  const { bed, solid } = buildBed();
  scene.add(bed, volume, partsGroup, key, fill, new HemisphereLight('#dbeaff', '#637489', 1.35));

  let view: View = 'perspective';
  const target = center.clone();
  let topFrameSize = 150;
  const render = () => {
    // Keep the grid visible from below while exposing the bottoms of the parts.
    solid.visible = camera.position.z >= 0;
    renderer.render(scene, camera);
  };

  function resize() {
    const w = host.clientWidth;
    const h = host.clientHeight;
    if (!w || !h) return;
    const aspect = w / h;
    // Keep the full plate in view when the centre panel is narrower than it is tall.
    perspective.aspect = aspect;
    perspective.fov = 2 * Math.atan(halfFovTangent / Math.min(1, aspect)) * 180 / Math.PI;
    perspective.updateProjectionMatrix();
    const halfHeight = Math.max(topFrameSize, topFrameSize * 0.99 / aspect);
    overhead.left = -halfHeight * aspect;
    overhead.right = halfHeight * aspect;
    overhead.top = halfHeight;
    overhead.bottom = -halfHeight;
    overhead.updateProjectionMatrix();
    renderer.setSize(w, h);
    render();
  }
  const observer = new ResizeObserver(resize);
  observer.observe(host);
  controls.addEventListener('change', render);

  function frame() {
    const box = new Box3(new Vector3(0, 0, 0), new Vector3(width, depth, volume.visible ? height : 0));
    for (const { mesh } of parts.values()) {
      // Keep the bed visible even when an oversized part is parked off to its side.
      if (mesh.position.x >= 0 && mesh.position.x <= width && mesh.position.y >= 0 && mesh.position.y <= depth) {
        box.expandByObject(mesh);
      }
    }
    box.getCenter(target);
    const size = box.getSize(new Vector3());
    topFrameSize = Math.max(size.x, size.y) * 0.68;
    if (view === 'perspective' && size.z < 35) target.z += 12;
    camera = view === 'perspective' ? perspective : overhead;
    controls.object = camera;
    controls.target.copy(target);
    if (view === 'perspective') {
      camera.position.copy(target).addScaledVector(threeQuarter, perspectiveDistance(box, target));
    } else {
      camera.position.copy(target).addScaledVector(view === 'top' ? top : bottom, 620);
    }
    camera.zoom = 1;
    controls.update();
    resize();
  }

  function sync(models: Part[], selected: number | null, issues: Map<number, string>) {
    for (const [id, { mesh, bounds }] of parts) {
      if (models.some(part => part.id === id)) continue;
      mesh.material.dispose();
      bounds.geometry.dispose();
      (bounds.material as LineBasicMaterial).dispose();
      partsGroup.remove(mesh, bounds);
      parts.delete(id);
    }
    for (const part of models) {
      const active = selected === part.id;
      const issue = issues.has(part.id);
      const color = issue ? '#ee807b' : part.color;
      let item = parts.get(part.id);
      if (!item) {
        const mesh = new Mesh(part.geometry, new MeshStandardMaterial({ roughness: 0.85, metalness: 0.05 }));
        mesh.userData.partId = part.id;
        const bounds = outline(rectangle(-0.5, -0.5, 1, 1, 0.06), color, 0.92);
        partsGroup.add(mesh, bounds);
        item = { mesh, bounds };
        parts.set(part.id, item);
      }
      item.mesh.position.copy(partOffset(part));
      item.mesh.quaternion.copy(part.orientation);
      item.mesh.material.color.set(color);
      item.mesh.material.emissive.set(color);
      item.mesh.material.emissiveIntensity = active ? 0.13 : 0.025;
      item.bounds.visible = active || issue;
      (item.bounds.material as LineBasicMaterial).color.set(color);
      item.bounds.position.set(part.x, part.y, 0);
      item.bounds.scale.set(part.bounds.size.x + 1.4, part.bounds.size.y + 1.4, 1);
    }
    render();
  }

  const ray = new Raycaster();
  let pointerStart: Vector2 | undefined;
  const pointerDown = (event: PointerEvent) => {
    pointerStart = event.button === 0 ? new Vector2(event.clientX, event.clientY) : undefined;
  };
  const pointerUp = (event: PointerEvent) => {
    if (!pointerStart || pointerStart.distanceTo(new Vector2(event.clientX, event.clientY)) > 5) return;
    const bounds = renderer.domElement.getBoundingClientRect();
    ray.setFromCamera(new Vector2((event.clientX - bounds.left) / bounds.width * 2 - 1,
      1 - (event.clientY - bounds.top) / bounds.height * 2), camera);
    const [hit] = ray.intersectObjects([...parts.values()].map(part => part.mesh), false);
    select(hit ? hit.object.userData.partId : null);
    pointerStart = undefined;
  };
  renderer.domElement.addEventListener('pointerdown', pointerDown);
  renderer.domElement.addEventListener('pointerup', pointerUp);

  frame();
  return {
    sync,
    frame,
    setView(next: View) { view = next; frame(); },
    showVolume(visible: boolean) { volume.visible = visible; frame(); },
    dispose() {
      observer.disconnect();
      controls.dispose();
      scene.traverse(object => {
        if (object instanceof Mesh || object instanceof LineSegments || object instanceof LineLoop) {
          if (!object.userData.partId) object.geometry.dispose();
          object.material.dispose();
        } else if (object instanceof Sprite) {
          object.material.map?.dispose();
          object.material.dispose();
        }
      });
      renderer.dispose();
      renderer.domElement.remove();
    },
  };
}
