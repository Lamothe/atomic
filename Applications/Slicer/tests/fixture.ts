export function box(width: number, depth: number, height: number, x = 0, y = 0) {
  const corners = [
    [0, 0, 0], [width, 0, 0], [width, depth, 0], [0, depth, 0],
    [0, 0, height], [width, 0, height], [width, depth, height], [0, depth, height],
  ];
  const faces = [
    0, 2, 1, 0, 3, 2, 4, 5, 6, 4, 6, 7,
    0, 1, 5, 0, 5, 4, 1, 2, 6, 1, 6, 5,
    2, 3, 7, 2, 7, 6, 3, 0, 4, 3, 4, 7,
  ];
  return new Float32Array(faces.flatMap(index =>
    [corners[index][0] + x, corners[index][1] + y, corners[index][2]],
  ));
}

export function asciiStl(vertices: Float32Array) {
  let text = 'solid box\n';
  for (let index = 0; index < vertices.length; index += 9) {
    text += 'facet normal 0 0 0\nouter loop\n';
    for (let vertex = index; vertex < index + 9; vertex += 3) {
      text += `vertex ${vertices[vertex]} ${vertices[vertex + 1]} ${vertices[vertex + 2]}\n`;
    }
    text += 'endloop\nendfacet\n';
  }
  return new TextEncoder().encode(text + 'endsolid box\n').buffer;
}

export function binaryStl(vertices: Float32Array) {
  const triangles = vertices.length / 9;
  const buffer = new ArrayBuffer(84 + triangles * 50);
  const view = new DataView(buffer);
  // Binary exports can start with the same word as ASCII STL.
  new TextEncoder().encodeInto('solid binary box', new Uint8Array(buffer));
  view.setUint32(80, triangles, true);
  for (let triangle = 0; triangle < triangles; triangle++) {
    for (let element = 0; element < 9; element++) {
      view.setFloat32(96 + triangle * 50 + element * 4, vertices[triangle * 9 + element], true);
    }
  }
  return buffer;
}
