import { resolve } from "node:path";
import { fileURLToPath } from "node:url";

// The desktop launcher passes one local path as a separate argument. Resolve
// relative paths in the invoking process, not the existing Electron instance.
export function parseOpenFileArg(argv, cwd) {
  const index = argv.indexOf("--open-file");
  if (index < 0) return null;
  const value = argv[index + 1];
  // Launching from the app menu leaves the %f argument empty.
  if (!value) return null;
  if (value.includes("\0")) return { error: "Choose a local video file." };
  if (/^file:/i.test(value)) {
    try {
      const url = new URL(value);
      if (url.search || url.hash) throw new Error();
      return { path: fileURLToPath(url) };
    } catch {
      return { error: "Choose a local video file." };
    }
  }
  if (/^[a-z][a-z\d+.-]*:\/\//i.test(value)) return { error: "Choose a local video file." };
  return { path: resolve(cwd, value) };
}
