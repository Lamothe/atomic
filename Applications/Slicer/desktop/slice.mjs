import { spawn } from 'node:child_process';
import { createReadStream, createWriteStream } from 'node:fs';
import { access, mkdtemp, open, rename, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { delimiter, dirname, join, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import { pipeline } from 'node:stream/promises';
import { layerHeights, machine, materials, maxTriangles } from '../machine.mjs';

const printerDefinition = 'creality_ender5.def.json';
const definitions = resolve(process.env.CURA_DEFINITIONS || '/usr/share/cura/resources/definitions');
const endMarker = ';ATOMIC_END_MOVES';

export function sliceSettings({ material, layerHeight, infill }) {
  if (!Object.hasOwn(materials, material) || !layerHeights.includes(layerHeight) ||
      !Number.isInteger(infill) || infill < 0 || infill > 100) {
    throw new Error('Choose a material, layer height, and infill from 0 to 100%.');
  }

  const preset = materials[material];
  const lineWidth = machine.nozzle;
  const firstLayer = 0.2;
  const start = [
    'G21', 'G90', 'M82', 'M220 S100', 'M221 S100', 'M107',
    `M140 S${preset.bed}`, 'M104 S150', 'G28',
    'G0 Z5 F600', `M190 S${preset.bed}`, `M109 S${preset.nozzle}`,
    ';Prime nozzle along the left edge',
    'G92 E0', 'G0 X3 Y20 F4200', 'G1 Z0.28 F600',
    'G1 Y200 E14 F1200', 'G0 X3.6 F2000', 'G1 Y20 E28 F1200',
    'G92 E0', 'G0 Z2 F600',
  ];

  // CuraEngine reads defaults but does not evaluate Cura's setting expressions.
  return {
    machine_width: machine.width,
    machine_depth: machine.depth,
    machine_height: machine.height,
    machine_nozzle_size: machine.nozzle,
    machine_name: machine.name,
    machine_center_is_zero: false,
    machine_gcode_flavor: 'RepRap (Marlin/Sprinter)',
    machine_heated_bed: true,
    machine_start_gcode: start.join('\n'),
    machine_end_gcode: endMarker,
    material_print_temp_prepend: false,
    material_bed_temp_prepend: false,
    material_diameter: machine.filament,
    material_print_temperature: preset.nozzle,
    material_print_temperature_layer_0: preset.nozzle,
    material_initial_print_temperature: preset.nozzle,
    material_final_print_temperature: preset.nozzle,
    material_standby_temperature: preset.nozzle,
    material_bed_temperature: preset.bed,
    material_bed_temperature_layer_0: preset.bed,
    layer_height: layerHeight,
    layer_height_0: firstLayer,
    wall_line_count: 3,
    wall_0_inset: 0,
    top_layers: Math.ceil(0.8 / layerHeight),
    bottom_layers: Math.ceil(0.8 / layerHeight),
    initial_bottom_layers: Math.ceil(0.8 / layerHeight),
    roofing_layer_count: 0,
    roofing_monotonic: false,
    skin_monotonic: true,
    infill_sparse_density: infill,
    infill_sparse_thickness: layerHeight,
    // Lines has one direction per layer, so spacing is width divided by density.
    infill_pattern: 'lines',
    infill_line_distance: infill ? lineWidth * 100 / infill : 0,
    infill_before_walls: false,
    speed_print: preset.speed,
    speed_infill: preset.speed,
    speed_wall: preset.speed * 0.6,
    speed_wall_0: preset.speed * 0.6,
    speed_wall_x: preset.speed * 0.8,
    speed_topbottom: preset.speed * 0.6,
    speed_layer_0: 20,
    speed_print_layer_0: 20,
    speed_travel: 120,
    speed_travel_layer_0: 65,
    retraction_amount: 5,
    retraction_extrusion_window: 5,
    retraction_speed: 40,
    retraction_retract_speed: 40,
    retraction_prime_speed: 40,
    cool_fan_speed: preset.fan,
    cool_fan_speed_min: preset.fan,
    cool_fan_speed_max: preset.fan,
    cool_fan_speed_0: 0,
    cool_fan_full_at_height: firstLayer + 3 * layerHeight,
    cool_fan_full_layer: 3,
    cool_min_temperature: preset.nozzle,
    support_enable: false,
    adhesion_type: 'none',
    center_object: false,
    // CuraEngine offsets input meshes from the plate centre to the Marlin origin.
    mesh_position_x: -machine.width / 2,
    mesh_position_y: -machine.depth / 2,
    mesh_position_z: 0,
    print_sequence: 'all_at_once',
    relative_extrusion: false,
  };
}

function validateMeshes(meshes) {
  if (!Array.isArray(meshes) || !meshes.length || meshes.length > 100) {
    throw new Error('Add between 1 and 100 parts to the build plate.');
  }
  const { left, right, front, back, gap } = machine.plate;
  const epsilon = 0.001;
  let triangleCount = 0;
  const footprints = [];
  for (const mesh of meshes) {
    if (!(mesh instanceof Float32Array) || !mesh.length || mesh.length % 9 !== 0) {
      throw new Error('A part could not be prepared for slicing.');
    }
    triangleCount += mesh.length / 9;
    if (triangleCount > maxTriangles) throw new Error('The plate exceeds 2 million triangles.');

    const min = [Infinity, Infinity, Infinity];
    const max = [-Infinity, -Infinity, -Infinity];
    for (let offset = 0; offset < mesh.length; offset += 3) {
      for (let axis = 0; axis < 3; axis++) {
        const value = mesh[offset + axis];
        if (!Number.isFinite(value)) throw new Error('A part contains invalid coordinates.');
        min[axis] = Math.min(min[axis], value);
        max[axis] = Math.max(max[axis], value);
      }
    }

    if (min[0] < left - epsilon || max[0] > right + epsilon ||
        min[1] < front - epsilon || max[1] > back + epsilon ||
        Math.abs(min[2]) > epsilon || max[2] <= epsilon || max[2] > machine.height + epsilon) {
      throw new Error('Every part must sit on the bed inside the printable area.');
    }
    for (const { min: otherMin, max: otherMax } of footprints) {
      if (min[0] < otherMax[0] + gap - epsilon && max[0] > otherMin[0] - gap + epsilon &&
          min[1] < otherMax[1] + gap - epsilon && max[1] > otherMin[1] - gap + epsilon) {
        throw new Error('Parts need at least 4 mm clearance. Run Auto-fit before exporting.');
      }
    }
    footprints.push({ min, max });
  }
}

function encodeStl(vertices) {
  const count = vertices.length / 9;
  const stl = Buffer.alloc(84 + count * 50);
  stl.writeUInt32LE(count, 80);
  for (let triangle = 0; triangle < count; triangle++) {
    // CuraEngine uses vertex winding. STL facet normals can be zero.
    const offset = 84 + triangle * 50 + 12;
    for (let vertex = 0; vertex < 9; vertex++) {
      stl.writeFloatLE(vertices[triangle * 9 + vertex], offset + vertex * 4);
    }
  }
  return stl;
}

function runCura(args, cwd, signal, onStage) {
  const paths = [definitions, join(definitions, '../extruders'), process.env.CURA_ENGINE_SEARCH_PATH];
  return new Promise((resolveRun, reject) => {
    const child = spawn(process.env.CURA_ENGINE || 'CuraEngine', args, {
      cwd,
      env: { ...process.env, CURA_ENGINE_SEARCH_PATH: paths.filter(Boolean).join(delimiter) },
      signal,
      stdio: ['ignore', 'ignore', 'pipe'],
      windowsHide: true,
    });
    let lastError;
    let abortError;
    child.on('error', error => { abortError = error; });
    const lines = createInterface({ input: child.stderr, crlfDelay: Infinity });
    lines.on('line', line => {
      const error = line.match(/\[(?:error|critical)\]\s*(.*)$/i);
      if (error) lastError = error[1];
      if (line.includes('Starting export')) onStage('Generating toolpaths…');
    });
    child.on('close', (code, exitSignal) => {
      if (abortError?.code === 'ENOENT') {
        reject(new Error('CuraEngine is missing. Install Cura and CuraEngine, then try again.'));
      } else if (abortError) {
        reject(abortError);
      } else if (code !== 0) {
        const detail = lastError || `CuraEngine exited with ${exitSignal || code}.`;
        reject(new Error(`Slicing failed. ${detail}`));
      } else {
        resolveRun();
      }
    });
  });
}

async function verifyGcode(path, partCount, signal) {
  const produced = new Set();
  let model;
  let layers = 0;
  let elapsed = 0;
  let printZ = 0;
  const limits = { X: machine.width, Y: machine.depth, Z: machine.height };
  const input = createReadStream(path, { signal });
  const lines = createInterface({ input, crlfDelay: Infinity });
  for await (const line of lines) {
    if (line.startsWith(';MESH:')) {
      model = line.match(/part-(\d+)\.stl$/)?.[1];
    } else if (line.startsWith(';LAYER:')) {
      layers++;
      model = undefined;
    } else if (line.startsWith(';TIME_ELAPSED:')) {
      elapsed = Number(line.slice(';TIME_ELAPSED:'.length));
    } else if (/^G[01]\s/.test(line)) {
      let xy = false;
      for (const [, axis, raw] of line.matchAll(/\s([XYZ])(-?\d+(?:\.\d+)?)/g)) {
        const position = Number(raw);
        if (position < 0 || position > limits[axis]) throw new Error('A generated move falls outside the build volume.');
        if (axis === 'Z') {
          if (layers) printZ = Math.max(printZ, position);
        } else xy = true;
      }
      if (model && xy && /^G1\s/.test(line) && /\sE-?\d/.test(line)) produced.add(model);
    }
  }
  if (produced.size !== partCount || !layers) {
    throw new Error('At least one part produced no toolpaths. Check that each STL is a solid with printable wall thickness.');
  }
  return { layers, elapsed, printZ };
}

function endMoves(printZ) {
  const parkZ = Math.min(machine.height, printZ + 5);
  const commands = ['M104 S0', 'M140 S0', 'M107'];
  if (parkZ - printZ >= 1) {
    commands.push(';Lower the bed, then park at the XY origin',
      'G90', `G0 Z${parkZ.toFixed(3)} F600`, 'G0 X0 Y0 F4200');
  } else {
    commands.push(';XY park skipped: less than 1 mm of Z travel remains');
  }
  commands.push('M400', 'M84 X Y E');
  return commands.join('\n');
}

async function stageGcode(source, destination, { elapsed, printZ }, signal) {
  // CuraEngine's standalone CLI leaves its provisional time and bounds in the header.
  const input = await open(source, 'r');
  const prefix = Buffer.alloc(8192);
  let bytesRead;
  let endOffset;
  try {
    ({ bytesRead } = await input.read(prefix));
    const { size } = await input.stat();
    const trailer = Buffer.alloc(Math.min(size, 4096));
    const trailerOffset = size - trailer.length;
    const { bytesRead: trailerBytes } = await input.read(trailer, 0, trailer.length, trailerOffset);
    const markerOffset = trailer.subarray(0, trailerBytes).indexOf(endMarker);
    if (markerOffset < 0) throw new Error('CuraEngine did not write the end-of-print marker.');
    endOffset = trailerOffset + markerOffset;
  } finally {
    await input.close();
  }
  const firstCommand = prefix.subarray(0, bytesRead).indexOf(';Generated with Cura');
  if (firstCommand < 0) throw new Error('CuraEngine did not write a recognised G-code header.');

  const metadata = prefix.subarray(0, firstCommand).toString('utf8').split(/\r?\n/)
    .filter(line => line.startsWith(';FLAVOR:') || line.startsWith(';Layer height:'));
  if (Number.isFinite(elapsed) && elapsed > 0) metadata.push(`;TIME:${Math.round(elapsed)}`);
  await pipeline(async function* () {
    yield metadata.join('\n') + '\n\n';
    yield* createReadStream(source, { start: firstCommand, end: endOffset - 1, signal });
    yield endMoves(printZ);
    yield* createReadStream(source, { start: endOffset + endMarker.length, signal });
  }, createWriteStream(destination, { flags: 'wx' }), { signal });
}

/**
 * @param {{ meshes: Float32Array[], settings: { material: string, layerHeight: number, infill: number },
 *   output: string, signal?: AbortSignal, onStage?: (stage: string) => void }} request
 */
export async function slicePlate({ meshes, settings, output, signal, onStage = () => {} }) {
  const options = sliceSettings(settings);
  validateMeshes(meshes);
  const definition = join(definitions, printerDefinition);
  try {
    await access(definition);
  } catch {
    throw new Error('The Cura printer definitions are missing. Install Cura or set CURA_DEFINITIONS to its definitions folder.');
  }

  const work = await mkdtemp(join(tmpdir(), 'atomic-slicer-'));
  let staged;
  try {
    const args = ['slice', '-p', '-m4', '-j', definition, '-o', 'plate.gcode'];
    for (const [setting, value] of Object.entries(options)) args.push('-s', `${setting}=${value}`);
    for (const [index, mesh] of meshes.entries()) {
      const name = `part-${index + 1}.stl`;
      await writeFile(join(work, name), encodeStl(mesh), { signal });
      args.push('-l', name);
    }

    onStage('Slicing the plate…');
    await runCura(args, work, signal, onStage);
    onStage('Checking G-code…');
    const generated = join(work, 'plate.gcode');
    const result = await verifyGcode(generated, meshes.length, signal);
    staged = await mkdtemp(join(dirname(output), '.atomic-slicer-'));
    const stagedFile = join(staged, 'plate.gcode');
    await stageGcode(generated, stagedFile, result, signal);
    signal?.throwIfAborted();
    await rename(stagedFile, output);
    return result;
  } finally {
    await Promise.all([
      rm(work, { recursive: true, force: true }),
      staged && rm(staged, { recursive: true, force: true }),
    ]);
  }
}
