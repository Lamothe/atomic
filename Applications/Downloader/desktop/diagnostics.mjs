// A GUI launcher can disappear while the app is still running. Its pipes are not a log destination.
export function terminalLog(stream, line) {
  if (stream.isTTY && stream.writable) stream.write(`${line}\n`);
}
