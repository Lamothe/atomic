# ATOMIC Image Viewer

A native GTK image viewer and screenshot tool for ATOMIC Desktop.

- **Open** a local image, or choose ATOMIC Image Viewer from the file manager's **Open With** menu. The image fits the window by default; **100%** shows it at original size with scrolling as needed.
- **Capture → Capture Region** hides the viewer while you drag an area of the desktop. Press **Esc** or right-click to cancel. **Capture Screen** grabs the entire active ATOMIC display. App captures are opened in memory, not written to the Screenshots folder or copied to the clipboard.
- **Highlight** draws translucent yellow marks. **Redact** draws opaque black marks. **Undo** removes the last mark. For sensitive details, zoom in and check the entire area is covered before sharing.
- **Save PNG** exports a flattened copy at the original image dimensions. The PNG contains the rendered pixels, not the source metadata or an editable annotation layer. Share the exported PNG, not the unedited original.

The desktop's **Print Screen** and **Shift+Print Screen** shortcuts still save and copy screenshots as before. In-app capture needs an ATOMIC Desktop release that supports the viewer's screenshot command. If you've just updated, sign out and back in to start the new compositor.

Build or run the viewer from the repository root:

```sh
dotnet run --project Applications/ImageViewer/src/Atomic.ImageViewer -- /path/to/image.png
scripts/build-suite.sh /tmp/atomic-image-viewer-stage image-viewer
```
